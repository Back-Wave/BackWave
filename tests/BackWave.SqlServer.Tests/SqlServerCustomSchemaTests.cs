using BackWave.Storage;
using Microsoft.Data.SqlClient;

namespace BackWave.SqlServer.Tests;

/// <summary>
/// The configurable schema name (ADR 0040): every store operation must work under a non-default
/// schema, the objects must live there, and an invalid name must fail fast.
/// </summary>
[Collection("sqlserver")]
public sealed class SqlServerCustomSchemaTests
{
    private const string Schema = "bw_alt";
    private static readonly DateTimeOffset T0 = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    private static NewJob Job(JobTags? tags = null)
        => new(Guid.NewGuid(), "custom-schema-job", "{}"u8.ToArray(), "default", T0)
        {
            Tags = tags ?? JobTags.Empty,
        };

    private static NewJob Successor(Guid slotId)
        => new(Guid.NewGuid(), "custom-schema-job", "{}"u8.ToArray(), "default", T0.AddDays(1)) { Parents = [slotId] };

    // The migrator is idempotent, so we (idempotently) provision the custom schema, then wipe its rows
    // for a clean slate. Self-sufficient: creates the test database if a custom-schema test runs first.
    private static async Task<SqlServerJobStore> FreshCustomSchemaStoreAsync()
    {
        var master = Environment.GetEnvironmentVariable("BACKWAVE_SQLSERVER_MASTER_DSN")
            ?? "Server=localhost,14330;User Id=sa;Password=BackWave!Passw0rd;TrustServerCertificate=true;Database=master";
        await using (var masterConnection = new SqlConnection(master))
        {
            await masterConnection.OpenAsync();
            await using var create = new SqlCommand(
                "IF DB_ID('backwave_test') IS NULL CREATE DATABASE [backwave_test]", masterConnection);
            await create.ExecuteNonQueryAsync();
        }

        await SqlServerMigrator.MigrateAsync(SqlServerTestDatabase.ConnectionString, Schema);

        await using (var connection = new SqlConnection(SqlServerTestDatabase.ConnectionString))
        {
            await connection.OpenAsync();
            await using var wipe = new SqlCommand(SqlServerTestDatabase.Wipe(Schema), connection);
            await wipe.ExecuteNonQueryAsync();
        }

        return new SqlServerJobStore(new SqlServerStoreOptions
        {
            ConnectionString = SqlServerTestDatabase.ConnectionString,
            SchemaName = Schema,
        });
    }

    [Fact]
    public async Task FullLifecycle_RunsEntirelyUnderTheConfiguredSchema()
    {
        var store = await FreshCustomSchemaStoreAsync();
        var job = Job(JobTags.Empty.WithTag("tenant", "acme").WithLabel("nightly"));

        Assert.Equal(EnqueueResult.Ok, await store.EnqueueAsync(job, now: T0));

        var claimed = await store.ClaimAsync(
            new ClaimRequest("w1", ["default"], MaxJobs: 8, LeaseDuration: TimeSpan.FromMinutes(1), Now: T0));
        var record = Assert.Single(claimed);
        Assert.Equal(job.JobId, record.JobId);
        Assert.Contains(JobTag.Keyed("tenant", "acme"), record.Tags);

        var beats = await store.HeartbeatAsync("w1", [job.JobId], TimeSpan.FromMinutes(1), now: T0);
        Assert.True(Assert.Single(beats).Renewed);

        Assert.Equal(
            OutcomeResult.Applied,
            await store.ReportOutcomeAsync(
                job.JobId, "w1", record.Attempt, new JobOutcome.Success(), now: T0,
                output: "result"u8.ToArray()));

        var listed = await store.ListJobsAsync(new JobQuery { State = JobState.Succeeded });
        Assert.Equal(job.JobId, Assert.Single(listed).JobId);

        var counts = await store.CountJobsAsync();
        Assert.Contains(counts, c => c is { Queue: "default", State: JobState.Succeeded, Count: 1 });

        var facet = await store.FacetAsync("tenant");
        Assert.Contains(facet, f => f is { Value: "acme", Count: 1 });
    }

    [Fact]
    public async Task Cancel_UnderCustomSchema_TransitionsAndIsQueryable()
    {
        var store = await FreshCustomSchemaStoreAsync();
        var job = Job();
        await store.EnqueueAsync(job, now: T0);

        Assert.Equal(CancelResult.CancelledImmediately, await store.CancelJobAsync(job.JobId, "operator", now: T0));

        var cancelled = await store.ListJobsAsync(new JobQuery { State = JobState.Cancelled });
        Assert.Equal(job.JobId, Assert.Single(cancelled).JobId);
    }

    [Fact]
    public async Task Objects_LiveInTheConfiguredSchema()
    {
        var store = await FreshCustomSchemaStoreAsync();
        await store.EnqueueAsync(Job(), now: T0);

        await using var connection = new SqlConnection(SqlServerTestDatabase.ConnectionString);
        await connection.OpenAsync();

        await using (var inSchema = new SqlCommand(
            $"SELECT count(*) FROM INFORMATION_SCHEMA.TABLES WHERE TABLE_SCHEMA = '{Schema}' AND TABLE_NAME = 'jobs'",
            connection))
        {
            Assert.Equal(1, (int)(await inSchema.ExecuteScalarAsync())!);
        }

        await using (var rows = new SqlCommand($"SELECT count(*) FROM {Schema}.jobs", connection))
        {
            Assert.Equal(1, (int)(await rows.ExecuteScalarAsync())!);
        }
    }

    [Fact]
    public async Task PumpStatuses_UnderCustomSchema_AreWrittenReapedAndListed()
    {
        var store = await FreshCustomSchemaStoreAsync();
        PumpStatus Pump(string workerId, DateTimeOffset at) => new()
        {
            WorkerId = workerId,
            WorkerGroup = "g",
            State = PumpState.Running,
            ReportedAt = at,
            ReportInterval = TimeSpan.FromSeconds(30),
        };
        await store.WritePumpStatusesAsync([Pump("old", T0)], reapBefore: T0, maxReap: 100);
        await store.WritePumpStatusesAsync([Pump("new", T0.AddHours(1))], reapBefore: T0.AddMinutes(1), maxReap: 100);

        Assert.Equal("new", Assert.Single(await store.ListPumpStatusesAsync()).WorkerId);

        await using var connection = new SqlConnection(SqlServerTestDatabase.ConnectionString);
        await connection.OpenAsync();
        await using var rows = new SqlCommand($"SELECT count(*) FROM {Schema}.pumps", connection);
        Assert.Equal(1, (int)(await rows.ExecuteScalarAsync())!);
    }

    [Fact]
    public async Task ObserverCursor_UnderTheConfiguredSchema_IsNotHeldByAnOpenWriterInAnotherSchema()
    {
        var defaultStore = await SqlServerTestDatabase.CreateFreshStoreAsync();
        var store = await FreshCustomSchemaStoreAsync();
        var claim = new ObserverClaimRequest(
            "obs", [JobState.Scheduled], WireName: null, Queue: null, "w1", MaxRows: 16, TimeSpan.FromMinutes(1), T0);
        Assert.Empty((await store.ClaimObserverDeliveriesAsync(claim)).Deliveries);

        await using var connection = new SqlConnection(SqlServerTestDatabase.ConnectionString);
        await connection.OpenAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        Assert.Equal(EnqueueResult.Ok, await defaultStore.EnqueueAsync(Job(), now: T0, transaction));

        var job = Job();
        Assert.Equal(EnqueueResult.Ok, await store.EnqueueAsync(job, now: T0));
        var delivery = Assert.Single((await store.ClaimObserverDeliveriesAsync(claim)).Deliveries);
        Assert.Equal(job.JobId, delivery.JobId);
        await store.ReportObserverDeliveriesAsync(new ObserverDeliveryReport(
            "obs", "w1", [new ObserverDeliveryOutcome(delivery.Position, ObserverDeliveryDisposition.Delivered)], T0));

        Assert.Equal(delivery.Position, await store.GetObserverCursorAsync("obs"));
    }

    [Fact]
    public async Task AgentsOperations_RunUnderTheConfiguredSchema()
    {
        var store = await FreshCustomSchemaStoreAsync();
        var workflowId = Guid.NewGuid();
        var address = new byte[StateBlobAddress.Length];
        Assert.Equal(WorkflowEnqueueResult.Ok, await store.StartRunAsync(
            new WorkflowDefinition { WorkflowId = workflowId, Members = [Job()] },
            T0, address, "state"u8.ToArray(), [new RunAttribute("tenant", "acme"), new RunAttribute(RunAttribute.RunKey, workflowId.ToString("D"))]));

        Assert.Equal(StateBlobPutResult.AlreadyPresent, await store.PutStateBlobAsync(workflowId, address, "other"u8.ToArray()));
        Assert.Equal("state"u8.ToArray(), (await store.GetStateBlobAsync(workflowId, address))!.Value.ToArray());
        Assert.Equal([workflowId], await store.FindRunsAsync("tenant", "acme", after: null, limit: 10));
        Assert.Equal(
            [(RunAttribute.RunKey, workflowId.ToString("D")), ("tenant", "acme")],
            (await store.GetRunAttributesAsync(workflowId)).Select(row => (row.Key, row.Value)));

        await using var connection = new SqlConnection(SqlServerTestDatabase.ConnectionString);
        await connection.OpenAsync();
        await using var rows = new SqlCommand(
            $"SELECT (SELECT count(*) FROM {Schema}.state_blobs) + (SELECT count(*) FROM {Schema}.agent_run_attributes)", connection);
        Assert.Equal(3, (int)(await rows.ExecuteScalarAsync())!);
    }

    [Fact]
    public async Task TheAuditExport_UnderTheConfiguredSchema_IsNotHeldByAnOpenAuditWriteInAnotherSchema()
    {
        var defaultStore = await SqlServerTestDatabase.CreateFreshStoreAsync();
        var store = await FreshCustomSchemaStoreAsync();
        var claim = new GovernanceExportClaimRequest("siem", "w1", 10, TimeSpan.FromMinutes(1), T0);
        Assert.Empty((await store.ClaimGovernanceExportAsync(claim)).Records);

        await using var connection = new SqlConnection(SqlServerTestDatabase.ConnectionString);
        await connection.OpenAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        Assert.Equal([GovernanceWriteResult.Recorded], await defaultStore.AppendGovernanceRecordsAsync([AuditRecord()], T0, transaction));

        var record = AuditRecord();
        Assert.Equal([GovernanceWriteResult.Recorded], await store.AppendGovernanceRecordsAsync([record], T0));
        Assert.Equal([record.RecordId], (await store.ClaimGovernanceExportAsync(claim)).Records.Select(r => r.Record.RecordId));
    }

    [Fact]
    public async Task AgentControlsAndDecisions_RunUnderTheConfiguredSchema()
    {
        var store = await FreshCustomSchemaStoreAsync();
        var control = new NewControl
        {
            ControlId = Guid.NewGuid(),
            ScopeKind = ControlScopeKind.Attribute,
            ScopeKey = "tenant",
            ScopeValue = "acme",
            Verb = ControlVerb.Disable,
            Actor = "alice",
            Reason = "incident",
        };
        Assert.Equal(ControlApplyResult.Applied, await store.ApplyControlAsync(control, null, T0));
        var applied = (await store.ReadControlsAsync()).Epoch;
        Assert.Equal(ControlLiftResult.Lifted, await store.LiftControlAsync(control.ControlId, "alice", null, T0));
        var job = Job();
        Assert.Equal(EnqueueResult.Ok, await store.EnqueueAsync(job, now: T0));
        var slot = Assert.Single(await store.ClaimAsync(new ClaimRequest("w1", ["default"], 1, TimeSpan.FromMinutes(5), T0)));
        var decision = new GovernanceRecord
        {
            RecordId = GovernanceRecordIds.Derive(slot.JobId, GovernanceRecordKind.EffectDecision, slot.Attempt),
            Kind = GovernanceRecordKind.EffectDecision,
            ExecutionId = slot.JobId,
            Attempt = slot.Attempt,
            ActionId = slot.JobId,
            ActorKind = GovernanceActorKind.Agent,
            Decision = GovernanceDecision.Allow,
            ControlEpoch = applied,
        };

        Assert.Equal(GovernanceWriteResult.EpochMoved, await store.RecordDecisionAsync(decision, T0));
        Assert.Equal(
            GovernanceWriteResult.Recorded,
            await store.RecordDecisionAsync(decision with { ControlEpoch = (await store.ReadControlsAsync()).Epoch }, T0));

        await using var connection = new SqlConnection(SqlServerTestDatabase.ConnectionString);
        await connection.OpenAsync();
        await using var rows = new SqlCommand(
            $"SELECT (SELECT count(*) FROM {Schema}.agent_controls) * 100 + (SELECT count(*) FROM {Schema}.agent_audit)", connection);
        Assert.Equal(103, (int)(await rows.ExecuteScalarAsync())!);
    }

    [Fact]
    public async Task SignalInboxOperations_RunUnderTheConfiguredSchema()
    {
        var store = await FreshCustomSchemaStoreAsync();
        var defaultSchema = await DefaultSchemaRowsAsync();
        var workflowId = Guid.NewGuid();
        var slot = Job();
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
        var claimed = Assert.IsType<WaitDecision.Claimed>(await store.DecideAsync(new WaitRequest
        {
            WorkflowId = workflowId,
            SlotId = slot.JobId,
            WaitKey = "approve",
            Successor = Successor(slot.JobId),
        }, T0));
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
        Assert.Equal(defaultSchema, await DefaultSchemaRowsAsync());
    }

    [Fact]
    public async Task CancelsWhileAControlIsActive_AndADeadlineDecision_RunUnderTheConfiguredSchema()
    {
        var store = await FreshCustomSchemaStoreAsync();
        var defaultSchema = await DefaultSchemaRowsAsync();
        var cancel = new NewControl
        {
            ControlId = Guid.NewGuid(),
            ScopeKind = ControlScopeKind.Attribute,
            ScopeKey = "tenant",
            ScopeValue = "acme",
            Verb = ControlVerb.Cancel,
            Actor = "alice",
            Reason = "incident",
        };
        Assert.Equal(ControlApplyResult.Applied, await store.ApplyControlAsync(cancel, null, T0));
        var marked = Guid.NewGuid();
        Assert.Equal(WorkflowEnqueueResult.Ok, await store.EnqueueWorkflowAsync(new WorkflowDefinition { WorkflowId = marked, Members = [Job()] }, T0));
        var job = Job();
        Assert.Equal(EnqueueResult.Ok, await store.EnqueueAsync(job, now: T0));

        Assert.Equal(ControlCancelResult.Cancelled, await store.MarkWorkflowCancelledWhileActiveAsync(cancel.ControlId, marked, T0));
        Assert.Equal(
            WorkflowEnqueueResult.WorkflowCancelled,
            await store.EnqueueWorkflowAsync(new WorkflowDefinition { WorkflowId = marked, Members = [Job()], IsAppend = true }, T0));
        Assert.Equal(ControlCancelResult.Cancelled, await store.CancelJobWhileActiveAsync(cancel.ControlId, job.JobId, "sweeper", T0));
        Assert.Equal(JobState.Cancelled, (await store.GetJobAsync(job.JobId))!.State);

        var waiting = Guid.NewGuid();
        var slot = Job();
        Assert.Equal(WorkflowEnqueueResult.Ok, await store.EnqueueWorkflowAsync(new WorkflowDefinition { WorkflowId = waiting, Members = [slot] }, T0));
        Assert.Contains(slot.JobId, (await store.ClaimAsync(new ClaimRequest("w1", ["default"], 10, TimeSpan.FromMinutes(5), T0))).Select(s => s.JobId));
        Assert.IsType<WaitDecision.TimedOut>(await store.DecideAsync(new WaitRequest
        {
            WorkflowId = waiting,
            SlotId = slot.JobId,
            WaitKey = "approve",
            Deadline = T0,
            Successor = Successor(slot.JobId),
        }, T0));

        Assert.Equal(defaultSchema, await DefaultSchemaRowsAsync());
    }

    [Fact]
    public async Task AgentControlOperations_RunUnderTheConfiguredSchema()
    {
        var store = await FreshCustomSchemaStoreAsync();
        var defaultSchema = await DefaultSchemaRowsAsync();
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
        var job = Job();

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
        Assert.Equal(defaultSchema, await DefaultSchemaRowsAsync());
    }

    [Fact]
    public async Task GovernanceAuditOperations_RunUnderTheConfiguredSchema()
    {
        var store = await FreshCustomSchemaStoreAsync();
        var defaultSchema = await DefaultSchemaRowsAsync();
        var queue = "agents-schema";
        Assert.Equal(EnqueueResult.Ok, await store.EnqueueAsync(new NewJob(Guid.NewGuid(), "agents-schema", "{}"u8.ToArray(), queue, T0), T0));
        var slot = Assert.Single(await store.ClaimAsync(new ClaimRequest("w1", [queue], 1, TimeSpan.FromMinutes(5), T0)));
        var runId = Guid.NewGuid();
        var tenant = new RunAttribute("tenant", "acme");
        var allow = new GovernanceRecord
        {
            RecordId = GovernanceRecordIds.Derive(slot.JobId, GovernanceRecordKind.EffectDecision, slot.Attempt),
            Kind = GovernanceRecordKind.EffectDecision,
            RunId = runId,
            ExecutionId = slot.JobId,
            Attempt = slot.Attempt,
            ActionId = slot.JobId,
            Decision = GovernanceDecision.Allow,
            ApprovalId = Guid.NewGuid(),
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
        Assert.Equal(defaultSchema, await DefaultSchemaRowsAsync());
    }

    [Fact]
    public async Task BudgetOperations_RunUnderTheConfiguredSchema()
    {
        var store = await FreshCustomSchemaStoreAsync();
        var defaultSchema = await DefaultSchemaRowsAsync();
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
        Assert.Equal(defaultSchema, await DefaultSchemaRowsAsync());
    }

    [Fact]
    public async Task RunContinuationOperations_RunUnderTheConfiguredSchema()
    {
        var store = await FreshCustomSchemaStoreAsync();
        var defaultSchema = await DefaultSchemaRowsAsync();
        var run = Guid.NewGuid();
        var address = new byte[StateBlobAddress.Length];
        var budget = new NewBudget { BudgetKey = $"run:{run:N}", Mode = BudgetMode.Hard, Unit = "tokens", Limit = 100, WorkflowId = run };
        Assert.Equal(WorkflowEnqueueResult.Ok, await store.StartRunAsync(
            new WorkflowDefinition { WorkflowId = run, Members = [Job()] },
            T0, address, "state"u8.ToArray(), [new RunAttribute(RunAttribute.RunKey, run.ToString("D"))], [budget]));
        var slot = Assert.Single(await store.ClaimAsync(new ClaimRequest("w1", ["default"], 1, TimeSpan.FromMinutes(5), T0)));
        SignalPost Signal(string dedupeKey) => new()
        {
            RunId = run,
            WorkflowId = run,
            SignalId = Guid.NewGuid(),
            WaitKey = "approve",
            DedupeKey = dedupeKey,
            Payload = "yes"u8.ToArray(),
        };
        WaitRequest Wait(Guid workflowId, Guid slotId) => new() { WorkflowId = workflowId, SlotId = slotId, WaitKey = "approve", Successor = Successor(slotId) };
        var taken = Signal("taken");
        Assert.Equal(SignalPostResult.Posted, await store.PostSignalAsync(taken, T0));
        Assert.IsType<WaitDecision.Claimed>(await store.DecideAsync(Wait(run, slot.JobId), T0));
        var segment = Guid.NewGuid();
        var continuation = new RunContinuation
        {
            RunId = run,
            From = run,
            Segment = new WorkflowDefinition { WorkflowId = segment, Members = [Job()] },
            Attributes = [new RunAttribute("tenant", "acme")],
            States = [address],
            OutputAddress = Enumerable.Repeat((byte)1, StateBlobAddress.Length).ToArray(),
            Output = "output"u8.ToArray(),
        };

        Assert.Equal(WorkflowEnqueueResult.Ok, await store.ContinueRunAsync(continuation, T0));
        Assert.Equal(WorkflowEnqueueResult.DuplicateWorkflow, await store.ContinueRunAsync(continuation, T0));
        var late = Signal("late");
        Assert.Equal(SignalPostResult.Posted, await store.PostSignalAsync(late, T0));
        Assert.Equal(BudgetSetResult.Changed, await store.SetBudgetAsync(budget with { Limit = 50 }, null, T0));
        Assert.Equal(segment, Assert.Single(await store.GetBudgetsAsync([budget.BudgetKey])).WorkflowId);
        Assert.Equal(new HashSet<Guid> { run, segment }, (await store.FindRunsAsync(RunAttribute.RunKey, run.ToString("D"), null, 10)).ToHashSet());
        var leased = Assert.Single(await store.ClaimAsync(new ClaimRequest("w1", ["default"], 1, TimeSpan.FromMinutes(5), T0)));
        Assert.Equal(late.SignalId, Assert.IsType<WaitDecision.Claimed>(await store.DecideAsync(Wait(segment, leased.JobId), T0)).Signal.SignalId);

        Assert.Equal(OutcomeResult.Applied, await store.ReportOutcomeAsync(slot.JobId, "w1", slot.Attempt, new JobOutcome.Success(), T0));
        Assert.Equal(1, await store.PurgeTerminalAsync(TerminalStateClass.SucceededOrCancelled, T0.AddDays(1), 10));
        Assert.Null(await store.GetWorkflowAsync(run));
        Assert.Equal(SignalPostResult.AlreadyPresent, await store.PostSignalAsync(taken with { WorkflowId = segment, SignalId = Guid.NewGuid() }, T0));
        Assert.Equal(segment, Assert.Single(await store.GetBudgetsAsync([budget.BudgetKey])).WorkflowId);
        Assert.Equal(OutcomeResult.Applied, await store.ReportOutcomeAsync(leased.JobId, "w1", leased.Attempt, new JobOutcome.Success(), T0));
        Assert.Equal(1, await store.PurgeTerminalAsync(TerminalStateClass.SucceededOrCancelled, T0.AddDays(1), 10));
        Assert.Null(await store.GetWorkflowAsync(segment));
        Assert.Empty(await store.GetBudgetsAsync([budget.BudgetKey]));
        Assert.Equal(defaultSchema, await DefaultSchemaRowsAsync());
    }

    [Fact]
    public async Task AnOpenAuditWrite_HoldsItsSchemasAuditResource_AndNotTheDefaultSchemas()
    {
        var store = await FreshCustomSchemaStoreAsync();
        await using var connection = new SqlConnection(SqlServerTestDatabase.ConnectionString);
        await connection.OpenAsync();
        await using var probe = new SqlConnection(SqlServerTestDatabase.ConnectionString);
        await probe.OpenAsync();
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            Assert.Equal([GovernanceWriteResult.Recorded], await store.AppendGovernanceRecordsAsync([AuditRecord()], T0, transaction));

            Assert.Equal((0, 1), (await FreeAsync(probe, $"{Schema}.agent_audit.0"), await FreeAsync(probe, "backwave.agent_audit.0")));
            await transaction.CommitAsync();
        }
        Assert.Equal(1, await FreeAsync(probe, $"{Schema}.agent_audit.0"));

        static async Task<int> FreeAsync(SqlConnection probe, string resource)
        {
            await using var test = new SqlCommand("SELECT APPLOCK_TEST(N'public', @resource, N'Exclusive', N'Session')", probe);
            test.Parameters.AddWithValue("resource", resource);
            return (int)(await test.ExecuteScalarAsync())!;
        }
    }

    // The index names of the jobs tables carry the schema name, which the rewrite replaces, so names are compared with
    // the schema name taken out. The names SQL Server generates for unnamed constraints differ between schemas, so
    // they are left out.
    [Fact]
    public async Task EveryObject_OfTheDefaultSchema_IsCreatedInTheConfiguredSchema()
    {
        await SqlServerTestDatabase.CreateFreshStoreAsync();
        await FreshCustomSchemaStoreAsync();

        var expected = await ObjectsAsync("backwave");
        string[] agents =
        [
            "USER_TABLE state_blobs", "USER_TABLE agent_run_attributes", "USER_TABLE agent_run_continuations", "USER_TABLE agent_runs",
            "USER_TABLE agent_inboxes", "USER_TABLE agent_signals", "USER_TABLE agent_holds", "USER_TABLE agent_timeouts", "USER_TABLE agent_taken_keys",
            "USER_TABLE agent_controls", "USER_TABLE agent_control_epoch", "USER_TABLE agent_audit", "USER_TABLE agent_audit_run_attributes",
            "USER_TABLE agent_audit_approvals", "USER_TABLE agent_audit_holds", "USER_TABLE agent_audit_exporters",
            "USER_TABLE agent_audit_horizon", "USER_TABLE agent_budgets", "USER_TABLE agent_budget_reservations",
            "USER_TABLE agent_budget_reservation_lines", "SEQUENCE_OBJECT agent_audit_sequence",
        ];
        Assert.All(agents, agent => Assert.Contains(agent, expected));
        Assert.All(expected.Where(o => o.Contains(" agent_", StringComparison.Ordinal) || o.Contains(" state_blobs", StringComparison.Ordinal)),
            o => Assert.DoesNotContain(SchemaName, o));
        Assert.Equal(expected, await ObjectsAsync(Schema));
    }

    private const string SchemaName = "<schema>";

    private static async Task<List<string>> ObjectsAsync(string schema)
    {
        await using var connection = new SqlConnection(SqlServerTestDatabase.ConnectionString);
        await connection.OpenAsync();
        await using var command = new SqlCommand(
            """
            SELECT o.type_desc + N' ' + o.name FROM sys.objects o WHERE o.schema_id = SCHEMA_ID(@schema) AND o.parent_object_id = 0
            UNION ALL
            SELECT N'COLUMN ' + t.name + N'.' + c.name + N' ' + TYPE_NAME(c.user_type_id) + N'(' + CAST(c.max_length AS nvarchar(10))
                   + N') ' + ISNULL(c.collation_name, N'') + CASE WHEN c.is_nullable = 1 THEN N' null' ELSE N'' END
                   + ISNULL(N' AS ' + cc.definition, N'')
            FROM sys.columns c
            JOIN sys.tables t ON t.object_id = c.object_id
            LEFT JOIN sys.computed_columns cc ON cc.object_id = c.object_id AND cc.column_id = c.column_id
            WHERE t.schema_id = SCHEMA_ID(@schema)
            UNION ALL
            SELECT N'INDEX ' + t.name + N' ' + CASE WHEN k.is_system_named = 1 THEN k.type_desc COLLATE DATABASE_DEFAULT ELSE i.name END + N' ' + i.type_desc
                   + CASE WHEN i.is_unique = 1 THEN N' unique' ELSE N'' END + ISNULL(N' WHERE ' + i.filter_definition, N'')
                   + N' (' + (SELECT STRING_AGG(COL_NAME(ic.object_id, ic.column_id), N', ') WITHIN GROUP (ORDER BY ic.is_included_column, ic.key_ordinal, ic.column_id)
                              FROM sys.index_columns ic WHERE ic.object_id = i.object_id AND ic.index_id = i.index_id) + N')'
            FROM sys.indexes i
            JOIN sys.tables t ON t.object_id = i.object_id
            LEFT JOIN sys.key_constraints k ON k.parent_object_id = i.object_id AND k.unique_index_id = i.index_id
            WHERE t.schema_id = SCHEMA_ID(@schema) AND i.type > 0
            UNION ALL
            SELECT N'FOREIGN KEY ' + OBJECT_NAME(f.parent_object_id) + N' -> ' + OBJECT_NAME(f.referenced_object_id) + N' ' + f.delete_referential_action_desc
            FROM sys.foreign_keys f WHERE f.schema_id = SCHEMA_ID(@schema)
            """,
            connection);
        command.Parameters.AddWithValue("schema", schema);
        var objects = new List<string>();
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            objects.Add(reader.GetString(0).Replace(schema, SchemaName, StringComparison.Ordinal));
        }
        objects.Sort(StringComparer.Ordinal);
        return objects;
    }

    private static async Task<List<string>> DefaultSchemaRowsAsync()
    {
        await using var connection = new SqlConnection(SqlServerTestDatabase.ConnectionString);
        await connection.OpenAsync();
        var tables = new List<string>();
        await using (var list = new SqlCommand("SELECT name FROM sys.tables WHERE schema_id = SCHEMA_ID('backwave') ORDER BY name", connection))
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
            await using var count = new SqlCommand($"SELECT COUNT(*), CHECKSUM_AGG(BINARY_CHECKSUM(*)) FROM backwave.[{table}]", connection);
            await using var reader = await count.ExecuteReaderAsync();
            await reader.ReadAsync();
            rows.Add($"{table}: {reader.GetInt32(0)} {(reader.IsDBNull(1) ? "" : reader.GetInt32(1))}");
        }
        return rows;
    }

    private static GovernanceRecord AuditRecord() => new()
    {
        RecordId = Guid.NewGuid(),
        Kind = GovernanceRecordKind.GrantChange,
        ActorKind = GovernanceActorKind.Application,
        Actor = "alice",
    };

    [Theory]
    [InlineData("has space")]
    [InlineData("has-dash")]
    [InlineData("has.dot")]
    [InlineData("1leading_digit")]
    [InlineData("drop;table")]
    [InlineData("")]
    public void InvalidSchemaName_IsRejectedWhenTheStoreIsCreated(string schema)
    {
        var exception = Assert.Throws<ArgumentException>(() => new SqlServerJobStore(new SqlServerStoreOptions
        {
            ConnectionString = SqlServerTestDatabase.ConnectionString,
            SchemaName = schema,
        }));
        Assert.Contains("valid SQL Server schema name", exception.Message);
    }
}
