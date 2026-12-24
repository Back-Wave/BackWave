using BackWave.Storage;
using Npgsql;

namespace BackWave.Postgres.Tests;

/// <summary>
/// The Agents tables under a configured schema name: the migration creates every one of them there, and every
/// Agents operation runs in a database that has no default schema at all, so a query that skipped the schema
/// rewrite fails instead of reaching the default tables.
/// </summary>
[Collection("postgres")]
public sealed class PostgresAgentsSchemaTests
{
    private const string Schema = "bw_agents";
    private const string Database = "backwave_agents_schema";
    private static readonly DateTimeOffset T0 = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task EveryTableAndFunction_OfTheDefaultSchema_IsCreatedInTheConfiguredSchema()
    {
        await using var dataSource = NpgsqlDataSource.Create(PostgresTestDatabase.ConnectionString);
        await using (var drop = dataSource.CreateCommand($"DROP SCHEMA IF EXISTS {Schema} CASCADE"))
        {
            await drop.ExecuteNonQueryAsync();
        }
        await PostgresMigrator.MigrateAsync(dataSource);
        await PostgresMigrator.MigrateAsync(dataSource, Schema);

        var expected = await ObjectsAsync(dataSource, "backwave");
        Assert.Contains("table state_blobs", expected);
        Assert.Contains("table agent_run_attributes", expected);
        Assert.Contains("table agent_run_continuations", expected);
        Assert.Contains("table agent_inboxes", expected);
        Assert.Contains("table agent_signals", expected);
        Assert.Contains("table agent_holds", expected);
        Assert.Contains("table agent_timeouts", expected);
        Assert.Contains("table agent_taken_keys", expected);
        Assert.Contains("table agent_controls", expected);
        Assert.Contains("table agent_control_epoch", expected);
        Assert.Contains("table agent_audit", expected);
        Assert.Contains("table agent_audit_run_attributes", expected);
        Assert.Contains("table agent_audit_approvals", expected);
        Assert.Contains("table agent_audit_holds", expected);
        Assert.Contains("table agent_audit_exporters", expected);
        Assert.Contains("table agent_audit_horizon", expected);
        Assert.Contains("table agent_budgets", expected);
        Assert.Contains("table agent_budget_reservations", expected);
        Assert.Contains("table agent_budget_reservation_lines", expected);
        Assert.Contains("table agent_runs", expected);
        Assert.Contains("function agent_audit_register", expected);
        Assert.Contains("function agent_audit_epoch_free", expected);
        Assert.Contains("trigger agent_audit_register on agent_audit", expected);
        Assert.Equal(expected, await ObjectsAsync(dataSource, Schema));
    }

    [Fact]
    public async Task EveryAgentsIndex_OfTheDefaultSchema_IsCreatedUnderASchemaNameOfTheLongestAllowedLength()
    {
        var longest = "bw_" + new string('x', 60);
        await using var dataSource = NpgsqlDataSource.Create(PostgresTestDatabase.ConnectionString);
        await using (var drop = dataSource.CreateCommand($"DROP SCHEMA IF EXISTS {longest} CASCADE"))
        {
            await drop.ExecuteNonQueryAsync();
        }
        await PostgresMigrator.MigrateAsync(dataSource);
        await PostgresMigrator.MigrateAsync(dataSource, longest);

        var expected = await AgentsIndexesAsync(dataSource, "backwave");
        Assert.Contains(expected, index => index.StartsWith("agent_signals ", StringComparison.Ordinal));
        Assert.Equal(expected, await AgentsIndexesAsync(dataSource, longest));
        await using (var drop = dataSource.CreateCommand($"DROP SCHEMA {longest} CASCADE"))
        {
            await drop.ExecuteNonQueryAsync();
        }
    }

    [Fact]
    public async Task AgentsOperations_RunUnderTheConfiguredSchema_WithNoDefaultSchemaInTheDatabase()
    {
        await using var store = await StoreInAnEmptyDatabaseAsync();
        var workflowId = Guid.NewGuid();
        var address = new byte[StateBlobAddress.Length];
        Assert.Equal(WorkflowEnqueueResult.Ok, await store.StartRunAsync(
            new WorkflowDefinition
            {
                WorkflowId = workflowId,
                Members = [new NewJob(Guid.NewGuid(), "agents-schema", "{}"u8.ToArray(), "default", T0)],
            },
            T0, address, "state"u8.ToArray(), [new RunAttribute("tenant", "acme")]));

        Assert.Equal(StateBlobPutResult.AlreadyPresent, await store.PutStateBlobAsync(workflowId, address, "other"u8.ToArray()));
        Assert.Equal("state"u8.ToArray(), (await store.GetStateBlobAsync(workflowId, address))!.Value.ToArray());
        Assert.Equal([workflowId], await store.FindRunsAsync("tenant", "acme", after: null, limit: 10));
    }

    [Fact]
    public async Task SignalInboxOperations_RunUnderTheConfiguredSchema_WithNoDefaultSchemaInTheDatabase()
    {
        await using var store = await StoreInAnEmptyDatabaseAsync();
        var workflowId = Guid.NewGuid();
        var slot = new NewJob(Guid.NewGuid(), "agents-schema", "{}"u8.ToArray(), "default", T0);
        Assert.Equal(WorkflowEnqueueResult.Ok, await store.EnqueueWorkflowAsync(
            new WorkflowDefinition { WorkflowId = workflowId, Members = [slot] }, T0));
        var leased = Assert.Single(await store.ClaimAsync(new ClaimRequest("w1", ["default"], 1, TimeSpan.FromMinutes(5), T0)));
        var signal = new SignalPost
        {
            RunId = workflowId,
            WorkflowId = workflowId,
            SignalId = Guid.NewGuid(),
            WaitKey = "approve",
            DedupeKey = "first",
            Payload = "yes"u8.ToArray(),
        };

        Assert.Equal(SignalPostResult.Posted, await store.PostSignalAsync(signal, T0));
        var claimed = Assert.IsType<WaitDecision.Claimed>(await store.DecideAsync(Wait(workflowId, slot.JobId, "approve"), T0));
        Assert.Equal(signal.SignalId, claimed.Signal.SignalId);
        Assert.Equal(SignalDenyResult.Denied, await store.DenySignalAsync(workflowId, slot.JobId, signal.SignalId, T0));
        var hold = new ControlHoldRequest
        {
            WorkflowId = workflowId,
            SlotId = slot.JobId,
            Attempt = leased.Attempt,
            Successor = Successor(slot.JobId),
            Reason = HoldReason.Paused,
            ControlId = Guid.NewGuid(),
        };
        Assert.IsType<WaitDecision.Held>(await store.HoldAsync(hold, T0));

        Assert.Equal(SignalDisposition.Denied, Assert.Single(await store.ListSignalsAsync(workflowId)).Disposition);
        Assert.Equal(hold.Successor.JobId, Assert.Single(await store.ListHoldsAsync(workflowId)).SuccessorJobId);
        Assert.Equal(slot.JobId, Assert.Single(await store.FindControlHoldsAsync(hold.ControlId, T0, after: null, limit: 10)).DecidingSlotId);
        Assert.Equal(SignalPostResult.Posted, await store.PostSignalAsync(signal with { SignalId = Guid.NewGuid(), DedupeKey = "second" }, T0));
        Assert.Equal(1, await store.ExpireSignalsAsync(workflowId, "approve", long.MaxValue, T0));
        Assert.Equal(2, (await store.ListRunSignalsAsync(workflowId, "approve")).Count);

        var later = T0.AddDays(1);
        Assert.Equal(OutcomeResult.Applied, await store.ReportOutcomeAsync(slot.JobId, "w1", leased.Attempt, new JobOutcome.Success(), T0));
        var successor = Assert.Single(await store.ClaimAsync(new ClaimRequest("w1", ["default"], 1, TimeSpan.FromMinutes(5), later)));
        Assert.Equal(OutcomeResult.Applied, await store.ReportOutcomeAsync(successor.JobId, "w1", successor.Attempt, new JobOutcome.Success(), later));
        Assert.Equal(2, await store.PurgeTerminalAsync(TerminalStateClass.SucceededOrCancelled, later, 10));
        Assert.Empty(await store.ListSignalsAsync(workflowId));
        Assert.Empty(await store.ListHoldsAsync(workflowId));
    }

    [Fact]
    public async Task AgentControlOperations_RunUnderTheConfiguredSchema_WithNoDefaultSchemaInTheDatabase()
    {
        await using var store = await StoreInAnEmptyDatabaseAsync();
        var goneRun = new NewControl
        {
            ControlId = Guid.NewGuid(),
            ScopeKind = ControlScopeKind.Level,
            ScopeKey = "run",
            ScopeValue = Guid.NewGuid().ToString("D"),
            Verb = ControlVerb.Quarantine,
            Actor = "alice",
            Reason = "incident",
            AuditHold = new GovernanceHoldScope.Runs(new RunAttribute("tenant", "acme")),
        };
        var heldExecution = new NewControl
        {
            ControlId = Guid.NewGuid(),
            ScopeKind = ControlScopeKind.Level,
            ScopeKey = "execution",
            ScopeValue = Guid.NewGuid().ToString("D"),
            Verb = ControlVerb.Revoke,
            Capability = "payments",
            Actor = "alice",
            Reason = "incident",
            AuditHold = new GovernanceHoldScope.Capability("payments"),
            RunId = Guid.NewGuid(),
        };
        var job = new NewJob(Guid.NewGuid(), "agents-schema", "{}"u8.ToArray(), "default", T0);

        Assert.Equal(ControlApplyResult.Applied, await store.ApplyControlAsync(goneRun, job, T0));
        Assert.Equal(ControlApplyResult.Applied, await store.ApplyControlAsync(heldExecution, null, T0));
        Assert.Equal(ControlApplyResult.AlreadyPresent, await store.ApplyControlAsync(goneRun, null, T0));
        Assert.NotNull(await store.GetJobAsync(job.JobId));
        var held = (await store.GetControlAsync(heldExecution.ControlId))!;
        Assert.Equal((heldExecution.AuditHold, heldExecution.RunId), (held.AuditHold, held.RunId));
        Assert.Equal(ControlWakeResult.Woken, await store.WakeWhileActiveAsync(goneRun.ControlId, job.JobId, "sweeper", T0));
        Assert.Equal(ControlLiftResult.Lifted, await store.LiftControlAsync(goneRun.ControlId, "bob", null, T0));
        Assert.Equal(ControlWakeResult.ControlEnded, await store.WakeWhileActiveAsync(goneRun.ControlId, job.JobId, "sweeper", T0));

        var read = await store.ReadControlsAsync();
        Assert.Equal((3L, heldExecution.ControlId), (read.Epoch, Assert.Single(read.Active).ControlId));
        Assert.Equal(1, await store.DeleteOrphanedControlsAsync());
        Assert.Null(await store.GetControlAsync(goneRun.ControlId));
        Assert.Equal(3, await store.ReadControlEpochAsync());
    }

    [Fact]
    public async Task GovernanceAuditOperations_RunUnderTheConfiguredSchema_WithNoDefaultSchemaInTheDatabase()
    {
        await using var store = await StoreInAnEmptyDatabaseAsync();
        var queue = "agents-schema";
        Assert.Equal(EnqueueResult.Ok, await store.EnqueueAsync(new NewJob(Guid.NewGuid(), "agents-schema", "{}"u8.ToArray(), queue, T0), T0));
        var slot = Assert.Single(await store.ClaimAsync(new ClaimRequest("w1", [queue], 1, TimeSpan.FromMinutes(5), T0)));
        var runId = Guid.NewGuid();
        var tenant = new RunAttribute("tenant", "acme");
        var approval = Guid.NewGuid();
        var allow = new GovernanceRecord
        {
            RecordId = GovernanceRecordIds.Derive(slot.JobId, GovernanceRecordKind.EffectDecision, slot.Attempt),
            Kind = GovernanceRecordKind.EffectDecision,
            RunId = runId,
            ExecutionId = slot.JobId,
            Attempt = slot.Attempt,
            ActionId = slot.JobId,
            Decision = GovernanceDecision.Allow,
            ApprovalId = approval,
            ControlEpoch = 0,
            RunAttributes = [tenant],
        };
        var quarantine = new NewControl
        {
            ControlId = Guid.NewGuid(),
            ScopeKind = ControlScopeKind.Level,
            ScopeKey = "run",
            ScopeValue = runId.ToString("D"),
            Verb = ControlVerb.Quarantine,
            Actor = "alice",
            Reason = "incident",
            AuditHold = new GovernanceHoldScope.Runs(tenant),
        };

        Assert.Equal(GovernanceWriteResult.Recorded, await store.RecordDecisionAsync(allow, T0));
        Assert.Equal(allow.RecordId, Assert.Single(await store.ListOpenDispatchesAsync(slot.JobId, 0, 10)).Record.RecordId);
        Assert.Equal(ControlApplyResult.Applied, await store.ApplyControlAsync(quarantine, null, T0));
        Assert.Equal(ControlLiftResult.Lifted, await store.LiftControlAsync(quarantine.ControlId, "bob", null, T0));
        Assert.Equal(T0, (await store.GetGovernanceHoldAsync(quarantine.ControlId))!.ReleasedAt);
        var hold = new GovernanceHold { HoldId = Guid.NewGuid(), Scope = new GovernanceHoldScope.Capability("refund"), Actor = "alice", Reason = "audit" };
        Assert.Equal(GovernanceHoldPlaceResult.Placed, await store.PlaceGovernanceHoldAsync(hold, T0));
        Assert.Equal(GovernanceHoldReleaseResult.Released, await store.ReleaseGovernanceHoldAsync(hold.HoldId, "bob", T0));

        var claim = await store.ClaimGovernanceExportAsync(new GovernanceExportClaimRequest("siem", "w1", 10, TimeSpan.FromSeconds(30), T0));
        Assert.Equal(3, claim.Records.Count);
        Assert.Equal(GovernanceExportReportResult.Applied, await store.ReportGovernanceExportAsync("siem", "w1", claim.Records[^1].Sequence, T0));
        Assert.Equal(claim.Records[^1].Sequence, Assert.Single(await store.ListGovernanceExportersAsync()).Cursor);
        Assert.Equal(3, (await store.ListGovernanceRecordsAsync(new GovernanceRecordQuery { Attributes = [tenant] })).Count);
        Assert.Equal(OutcomeResult.Applied, await store.ReportOutcomeAsync(slot.JobId, "w1", slot.Attempt, new JobOutcome.Success(), T0));
        Assert.Equal(3, await store.PurgeGovernanceRecordsAsync(T0.AddDays(1), 10));
        Assert.True(await store.RemoveGovernanceExporterAsync("siem"));
        Assert.Empty(await store.ListGovernanceRecordsAsync(new GovernanceRecordQuery()));
    }

    [Fact]
    public async Task BudgetOperations_RunUnderTheConfiguredSchema_WithNoDefaultSchemaInTheDatabase()
    {
        await using var store = await StoreInAnEmptyDatabaseAsync();
        var run = Guid.NewGuid();
        var slot = new NewJob(Guid.NewGuid(), "agents-schema", "{}"u8.ToArray(), "default", T0);
        var runBudget = new NewBudget { BudgetKey = $"run:{run:N}", Mode = BudgetMode.Hard, Unit = "tokens", Limit = 100, WorkflowId = run };
        var global = new NewBudget { BudgetKey = "global", Mode = BudgetMode.Soft, Unit = "tokens" };
        var job = new NewJob(Guid.NewGuid(), "agents-schema", "{}"u8.ToArray(), "other", T0);
        Assert.Equal(WorkflowEnqueueResult.Ok, await store.StartRunAsync(
            new WorkflowDefinition { WorkflowId = run, Members = [slot] },
            T0, new byte[StateBlobAddress.Length], "state"u8.ToArray(), [], [runBudget]));
        Assert.Equal(BudgetSetResult.Created, await store.SetBudgetAsync(global, job, T0));
        Assert.Equal(BudgetSetResult.Changed, await store.SetBudgetAsync(runBudget with { Limit = 50 }, null, T0));
        Assert.NotNull(await store.GetJobAsync(job.JobId));
        var leased = Assert.Single(await store.ClaimAsync(new ClaimRequest("w1", ["default"], 1, TimeSpan.FromMinutes(5), T0)));
        BudgetReservation Reservation(long bound) => new()
        {
            ReservationId = Guid.NewGuid(),
            WorkflowId = run,
            JobId = slot.JobId,
            Attempt = leased.Attempt,
            Bound = bound,
            Lines = [runBudget, global],
        };
        var (funded, released, reclaimed, open) = (Reservation(10), Reservation(5), Reservation(7), Reservation(2));
        funded = funded with
        {
            Decision = new GovernanceRecord
            {
                RecordId = GovernanceRecordIds.Derive(slot.JobId, GovernanceRecordKind.EffectDecision, leased.Attempt),
                Kind = GovernanceRecordKind.EffectDecision,
                RunId = run,
                ExecutionId = slot.JobId,
                Attempt = leased.Attempt,
                ActionId = slot.JobId,
                Decision = GovernanceDecision.Allow,
                ControlEpoch = 0,
            },
        };

        foreach (var reservation in new[] { funded, released, reclaimed, open })
        {
            Assert.IsType<BudgetReserveResult.Reserved>(await store.ReserveAsync(reservation, T0));
        }
        Assert.Single(await store.ListGovernanceRecordsAsync(new GovernanceRecordQuery { ExecutionId = slot.JobId }));
        Assert.Equal(BudgetCloseResult.Closed, await store.ReleaseAsync(released.ReservationId));
        Assert.Equal(BudgetCloseResult.Closed, await store.SettleAsync(funded.ReservationId, 3));
        Assert.Equal(OutcomeResult.Applied, await store.ReportOutcomeAsync(slot.JobId, "w1", leased.Attempt, new JobOutcome.Success(), T0));
        Assert.Equal(1, await store.ReclaimAsync(T0, 1));
        Assert.Equal(
            [(global.BudgetKey, 10L, 2L), (runBudget.BudgetKey, 10L, 2L)],
            (await store.GetBudgetsAsync([runBudget.BudgetKey, global.BudgetKey])).Select(b => (b.BudgetKey, b.Consumed, b.Reserved)));

        Assert.Equal(1, await store.PurgeTerminalAsync(TerminalStateClass.SucceededOrCancelled, T0.AddDays(1), 10));
        Assert.Null(await store.GetWorkflowAsync(run));
        var kept = Assert.Single(await store.GetBudgetsAsync([runBudget.BudgetKey, global.BudgetKey]));
        Assert.Equal((global.BudgetKey, 12L, 0L), (kept.BudgetKey, kept.Consumed, kept.Reserved));
        Assert.Equal(BudgetCloseResult.NotFound, await store.SettleAsync(open.ReservationId, 1));
    }

    [Fact]
    public async Task RunContinuationOperations_RunUnderTheConfiguredSchema_WithNoDefaultSchemaInTheDatabase()
    {
        await using var store = await StoreInAnEmptyDatabaseAsync();
        var run = Guid.NewGuid();
        var address = new byte[StateBlobAddress.Length];
        var budget = new NewBudget { BudgetKey = $"run:{run:N}", Mode = BudgetMode.Hard, Unit = "tokens", Limit = 100, WorkflowId = run };
        Assert.Equal(WorkflowEnqueueResult.Ok, await store.StartRunAsync(
            new WorkflowDefinition { WorkflowId = run, Members = [new NewJob(Guid.NewGuid(), "agents-schema", "{}"u8.ToArray(), "default", T0)] },
            T0, address, "state"u8.ToArray(), [new RunAttribute(RunAttribute.RunKey, run.ToString("D"))], [budget]));
        var slot = Assert.Single(await store.ClaimAsync(new ClaimRequest("w1", ["default"], 1, TimeSpan.FromMinutes(5), T0)));
        var taken = Signal(run, "taken");
        Assert.Equal(SignalPostResult.Posted, await store.PostSignalAsync(taken, T0));
        Assert.IsType<WaitDecision.Claimed>(await store.DecideAsync(Wait(run, slot.JobId, "approve"), T0));
        var segment = Guid.NewGuid();
        var root = new NewJob(Guid.NewGuid(), "agents-schema", "{}"u8.ToArray(), "default", T0);
        var continuation = new RunContinuation
        {
            RunId = run,
            From = run,
            Segment = new WorkflowDefinition { WorkflowId = segment, Members = [root] },
            Attributes = [new RunAttribute("tenant", "acme")],
            States = [address],
            OutputAddress = Enumerable.Repeat((byte)1, StateBlobAddress.Length).ToArray(),
            Output = "output"u8.ToArray(),
        };

        Assert.Equal(WorkflowEnqueueResult.Ok, await store.ContinueRunAsync(continuation, T0));
        Assert.Equal(WorkflowEnqueueResult.DuplicateWorkflow, await store.ContinueRunAsync(continuation, T0));
        var late = Signal(run, "late");
        Assert.Equal(SignalPostResult.Posted, await store.PostSignalAsync(late, T0));
        Assert.Equal(BudgetSetResult.Changed, await store.SetBudgetAsync(budget with { Limit = 50 }, null, T0));
        Assert.Equal(segment, Assert.Single(await store.GetBudgetsAsync([budget.BudgetKey])).WorkflowId);
        Assert.Equal(new HashSet<Guid> { run, segment }, (await store.FindRunsAsync(RunAttribute.RunKey, run.ToString("D"), null, 10)).ToHashSet());
        var leased = Assert.Single(await store.ClaimAsync(new ClaimRequest("w1", ["default"], 1, TimeSpan.FromMinutes(5), T0)));
        Assert.Equal(late.SignalId, Assert.IsType<WaitDecision.Claimed>(await store.DecideAsync(Wait(segment, leased.JobId, "approve"), T0)).Signal.SignalId);

        Assert.Equal(OutcomeResult.Applied, await store.ReportOutcomeAsync(slot.JobId, "w1", slot.Attempt, new JobOutcome.Success(), T0));
        Assert.Equal(1, await store.PurgeTerminalAsync(TerminalStateClass.SucceededOrCancelled, T0.AddDays(1), 10));
        Assert.Null(await store.GetWorkflowAsync(run));
        Assert.Equal(SignalPostResult.AlreadyPresent, await store.PostSignalAsync(taken with { WorkflowId = segment, SignalId = Guid.NewGuid() }, T0));
        Assert.Equal(segment, Assert.Single(await store.GetBudgetsAsync([budget.BudgetKey])).WorkflowId);
        Assert.Equal(OutcomeResult.Applied, await store.ReportOutcomeAsync(leased.JobId, "w1", leased.Attempt, new JobOutcome.Success(), T0));
        Assert.Equal(1, await store.PurgeTerminalAsync(TerminalStateClass.SucceededOrCancelled, T0.AddDays(1), 10));
        Assert.Null(await store.GetWorkflowAsync(segment));
        Assert.Empty(await store.GetBudgetsAsync([budget.BudgetKey]));
    }

    private static SignalPost Signal(Guid run, string dedupeKey) => new()
    {
        RunId = run,
        WorkflowId = run,
        SignalId = Guid.NewGuid(),
        WaitKey = "approve",
        DedupeKey = dedupeKey,
        Payload = "yes"u8.ToArray(),
    };

    private static WaitRequest Wait(Guid workflowId, Guid slotId, string waitKey) => new()
    {
        WorkflowId = workflowId,
        SlotId = slotId,
        WaitKey = waitKey,
        Successor = Successor(slotId),
    };

    private static NewJob Successor(Guid slotId)
        => new(Guid.NewGuid(), "agents-schema", "{}"u8.ToArray(), "default", T0.AddDays(1)) { Parents = [slotId] };

    // DROP DATABASE waits for an immediate checkpoint of the whole server,
    // which on a loaded disk outlasts the 30 s command timeout. So it runs only to remove
    // a database that an interrupted drop left invalid (datconnlimit -2).
    private static async Task<PostgresJobStore> StoreInAnEmptyDatabaseAsync()
    {
        await using (var admin = NpgsqlDataSource.Create(PostgresTestDatabase.ConnectionString))
        {
            await using var exists = admin.CreateCommand(
                $"SELECT 1 FROM pg_database WHERE datname = '{Database}' AND datconnlimit <> -2");
            if (await exists.ExecuteScalarAsync() is null)
            {
                await using var drop = admin.CreateCommand($"DROP DATABASE IF EXISTS {Database}");
                await drop.ExecuteNonQueryAsync();
                await using var create = admin.CreateCommand($"CREATE DATABASE {Database}");
                await create.ExecuteNonQueryAsync();
            }
        }
        var connectionString = new NpgsqlConnectionStringBuilder(PostgresTestDatabase.ConnectionString)
        {
            Database = Database,
            MaxPoolSize = 4,
        }.ConnectionString;
        await using (var dataSource = NpgsqlDataSource.Create(connectionString))
        {
            await using var drop = dataSource.CreateCommand($"DROP SCHEMA IF EXISTS backwave, {Schema} CASCADE");
            await drop.ExecuteNonQueryAsync();
        }
        return new PostgresJobStore(new PostgresStoreOptions
        {
            ConnectionString = connectionString,
            SchemaName = Schema,
            AutoMigrate = true,
        });
    }

    // Each index of the Agents tables as its table, its name, and its definition with the schema taken out.
    private static async Task<SortedSet<string>> AgentsIndexesAsync(NpgsqlDataSource dataSource, string schema)
    {
        await using var command = dataSource.CreateCommand(
            """
            SELECT tablename || ' ' || indexname || ' ' || replace(indexdef, schemaname || '.', '')
            FROM pg_indexes
            WHERE schemaname = @schema AND (tablename LIKE 'agent\_%' OR tablename = 'state_blobs')
            """);
        command.Parameters.AddWithValue("schema", schema);
        var indexes = new SortedSet<string>(StringComparer.Ordinal);
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            indexes.Add(reader.GetString(0));
        }
        return indexes;
    }

    private static async Task<SortedSet<string>> ObjectsAsync(NpgsqlDataSource dataSource, string schema)
    {
        await using var command = dataSource.CreateCommand(
            """
            SELECT 'table ' || table_name FROM information_schema.tables WHERE table_schema = @schema
            UNION ALL
            SELECT 'function ' || routine_name FROM information_schema.routines WHERE routine_schema = @schema
            UNION ALL
            SELECT 'trigger ' || trigger_name || ' on ' || event_object_table FROM information_schema.triggers
            WHERE trigger_schema = @schema
            """);
        command.Parameters.AddWithValue("schema", schema);
        var objects = new SortedSet<string>(StringComparer.Ordinal);
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            objects.Add(reader.GetString(0));
        }
        return objects;
    }
}
