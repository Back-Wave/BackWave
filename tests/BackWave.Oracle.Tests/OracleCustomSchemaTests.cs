using BackWave.Storage;
using Oracle.ManagedDataAccess.Client;

namespace BackWave.Oracle.Tests;

/// <summary>
/// The configurable schema name (ADR 0040): every store operation must work under a non-default schema,
/// and the objects must live there.
///
/// A schema is a user on Oracle, so the non-default schema is a dedicated bw_alt user, provisioned via
/// SYSTEM the same way the torture target isolates itself. The store connects as that user with its
/// SchemaName set to match, so every rewritten query runs against the bw_alt schema and nowhere else. An
/// invalid schema name is already rejected by OracleAdapterTests, so that theory is not repeated here.
/// </summary>
[Collection("oracle")]
public sealed class OracleCustomSchemaTests : IAsyncLifetime
{
    private const string Schema = "bw_alt";
    private static readonly DateTimeOffset T0 = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    private static readonly string BaseConnectionString = OracleTestDatabase.ConnectionString;

    // The store connection: the same service as the base DSN, but as the isolated bw_alt user. Pooling is
    // off so no session lingers in a pool to block the DROP USER between tests.
    private static readonly string SchemaConnectionString =
        new OracleConnectionStringBuilder(BaseConnectionString)
        {
            UserID = Schema,
            Password = OracleTestDatabase.SchemaPassword(Schema),
            Pooling = false,
        }.ConnectionString;

    private static NewJob Job(JobTags? tags = null)
        => new(Guid.NewGuid(), "custom-schema-job", "{}"u8.ToArray(), "default", T0)
        {
            Tags = tags ?? JobTags.Empty,
        };

    private static NewJob Successor(Guid slotId)
        => new(Guid.NewGuid(), "custom-schema-job", "{}"u8.ToArray(), "default", T0.AddDays(1)) { Parents = [slotId] };

    // A fresh, empty custom-schema user with an auto-migrating store pointed at it. The store migrates the
    // schema lazily on its first operation.
    private static async Task<OracleJobStore> FreshCustomSchemaStoreAsync()
    {
        await OracleTestDatabase.ResetUserAsync(Schema);
        return new OracleJobStore(new OracleStoreOptions
        {
            ConnectionString = SchemaConnectionString,
            SchemaName = Schema,
            AutoMigrate = true,
        });
    }

    [Fact]
    public async Task FullLifecycle_RunsEntirelyUnderTheConfiguredSchema()
    {
        var store = await FreshCustomSchemaStoreAsync();
        var job = Job(JobTags.Empty.WithTag("tenant", "acme").WithLabel("nightly"));

        // Enqueue, claim, heartbeat, and report a success with output - the multi-statement write paths.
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

        // Read paths: list, count, and a tag facet.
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

        await using var connection = new OracleConnection(SchemaConnectionString);
        await connection.OpenAsync();

        // The jobs table exists under the configured schema (Oracle folds unquoted names to upper case)...
        await using (var inSchema = connection.CreateCommand())
        {
            inSchema.CommandText =
                "SELECT count(*) FROM all_tables WHERE owner = :owner AND table_name = 'JOBS'";
            inSchema.Parameters.Add(new OracleParameter("owner", Schema.ToUpperInvariant()));
            Assert.Equal(1, Convert.ToInt32(await inSchema.ExecuteScalarAsync()));
        }

        // ...and the row the store wrote is visible there, addressed by the schema-qualified name.
        await using (var rows = connection.CreateCommand())
        {
            rows.CommandText = $"SELECT count(*) FROM {Schema}.jobs";
            Assert.Equal(1, Convert.ToInt32(await rows.ExecuteScalarAsync()));
        }
    }

    // The Postgres twin also migrates under a schema name of the longest allowed length, because Postgres cuts
    // an index name at 63 bytes. Oracle allows 128-byte names, so that case does not apply here.
    [Fact]
    public async Task EveryObject_OfTheDefaultSchema_IsCreatedInTheConfiguredSchema()
    {
        await OracleTestDatabase.ResetUserAsync(Schema);
        await OracleMigrator.MigrateAsync(BaseConnectionString);
        await OracleMigrator.MigrateAsync(SchemaConnectionString, Schema);

        var expected = await ObjectsAsync(BaseConnectionString);
        string[] agents =
        [
            "TABLE STATE_BLOBS", "TABLE AGENT_RUN_ATTRIBUTES", "TABLE AGENT_RUN_CONTINUATIONS", "TABLE AGENT_RUNS", "TABLE AGENT_INBOXES",
            "TABLE AGENT_SIGNALS", "TABLE AGENT_HOLDS", "TABLE AGENT_TIMEOUTS", "TABLE AGENT_TAKEN_KEYS",
            "TABLE AGENT_CONTROLS", "TABLE AGENT_CONTROL_EPOCH", "TABLE AGENT_AUDIT", "TABLE AGENT_AUDIT_RUN_ATTRIBUTES",
            "TABLE AGENT_AUDIT_APPROVALS", "TABLE AGENT_AUDIT_HOLDS", "TABLE AGENT_AUDIT_EXPORTERS",
            "TABLE AGENT_AUDIT_HORIZON", "TABLE AGENT_AUDIT_EPOCH_0", "TABLE AGENT_AUDIT_EPOCH_1", "TABLE AGENT_BUDGETS",
            "TABLE AGENT_BUDGET_RESERVATIONS", "TABLE AGENT_BUDGET_RESERVATION_LINES",
            "FUNCTION AGENT_AUDIT_EPOCH_FREE VALID", "TRIGGER AGENT_AUDIT_REGISTER VALID",
        ];
        Assert.All(agents, agent => Assert.Contains(expected, o => o.StartsWith(agent, StringComparison.Ordinal)));
        Assert.Equal(expected, await ObjectsAsync(SchemaConnectionString));
    }

    // The bw_alt user has no grant on the backwave schema, so a query that skipped the schema rewrite fails
    // instead of reaching the default tables.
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
    }

    [Fact]
    public async Task SignalInboxOperations_RunUnderTheConfiguredSchema()
    {
        var store = await FreshCustomSchemaStoreAsync();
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
    }

    [Fact]
    public async Task AgentControlOperations_RunUnderTheConfiguredSchema()
    {
        var store = await FreshCustomSchemaStoreAsync();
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
    }

    // The export claim runs the audit commit horizon, whose trigger and probe function live in the schema too.
    [Fact]
    public async Task GovernanceAuditOperations_RunUnderTheConfiguredSchema()
    {
        var store = await FreshCustomSchemaStoreAsync();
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
    }

    [Fact]
    public async Task BudgetOperations_RunUnderTheConfiguredSchema()
    {
        var store = await FreshCustomSchemaStoreAsync();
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
    public async Task RunContinuationOperations_RunUnderTheConfiguredSchema()
    {
        var store = await FreshCustomSchemaStoreAsync();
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
    }

    // The names Oracle generates (the constraint and LOB indexes, the LOB segments, the identity sequences) differ
    // from schema to schema, so they are left out.
    // The migration lock's table is left out too: a schema that an older build migrated to this version lacks it.
    private static async Task<SortedSet<string>> ObjectsAsync(string connectionString)
    {
        await using var connection = new OracleConnection(connectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText =
            """
            SELECT object_type || ' ' || object_name || ' ' || status FROM user_objects
            WHERE object_name NOT LIKE 'SYS\_%' ESCAPE '\' AND object_name NOT LIKE 'ISEQ$$\_%' ESCAPE '\'
              AND object_name <> 'MIGRATION_LOCK'
            """;
        var objects = new SortedSet<string>(StringComparer.Ordinal);
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            objects.Add(reader.GetString(0));
        }
        return objects;
    }

    [Fact]
    public async Task OutOfBandMigrator_ProvisionsAndVerifiesTheCustomSchema()
    {
        await OracleTestDatabase.ResetUserAsync(Schema);

        // The public out-of-band API applies and verifies the versioned scripts under the name.
        await OracleMigrator.MigrateAsync(SchemaConnectionString, Schema);
        await OracleMigrator.VerifySchemaVersionAsync(SchemaConnectionString, Schema);

        // A store configured with only-verify (no auto-migrate) then runs against it.
        var store = new OracleJobStore(new OracleStoreOptions
        {
            ConnectionString = SchemaConnectionString,
            SchemaName = Schema,
        });
        Assert.Equal(EnqueueResult.Ok, await store.EnqueueAsync(Job(), now: T0));
    }

    [Fact]
    public async Task RepeatedTags_UnderCustomSchema_LandOnceAndRaiseNoDuplicateKey()
    {
        var store = await FreshCustomSchemaStoreAsync();
        var tag = JobTag.Keyed("tenant", "acme");
        var job = Job(JobTags.Empty.WithTag("tenant", "acme"));
        Assert.Equal(EnqueueResult.Ok, await store.EnqueueAsync(job, now: T0));

        var record = Assert.Single(await store.ClaimAsync(
            new ClaimRequest("w1", ["default"], MaxJobs: 8, LeaseDuration: TimeSpan.FromMinutes(1), Now: T0)));

        // The batch tag insert defends against a duplicate key three ways, and only one of them is
        // schema-sensitive: the IGNORE_ROW_ON_DUPKEY_INDEX hint names its table unqualified, because
        // Oracle resolves a hint against the name written in the statement rather than against its owner.
        // A hint that fails to resolve is DROPPED IN SILENCE - no error, no warning - so under a custom
        // schema a mis-shaped hint leaves the insert with no arbiter and the whole batch fails on
        // ORA-00001. That failure mode exists only here, which is why this case lives in this class.
        //
        // Both duplicate shapes ride in one call. The tag already on the job is the one the anti-join
        // catches, because the table holds it. The tag named twice inside this payload is the one the
        // anti-join cannot catch, because the insert reads the table as it stood before the statement.
        var results = await store.ReportOutcomesAsync(
            [
                new OutcomeReport(job.JobId, "w1", record.Attempt, new JobOutcome.Success())
                {
                    AddedTags = JobTags.Empty.WithTag("tenant", "acme").WithLabel("nightly"),
                },
                new OutcomeReport(job.JobId, "w1", record.Attempt, new JobOutcome.Success())
                {
                    AddedTags = JobTags.Empty.WithTag("tenant", "acme").WithLabel("nightly"),
                },
            ],
            now: T0);
        Assert.All(results, result => Assert.Equal(OutcomeResult.Applied, result.Result));

        // Set semantics: two tags, each once, however many times they were reported.
        var stored = (await store.GetJobAsync(job.JobId))!.Tags;
        Assert.Equal(2, stored.Count);
        Assert.Contains(tag, stored);
        Assert.Contains(JobTag.Label("nightly"), stored);

        var facet = await store.FacetAsync("tenant");
        Assert.Contains(facet, f => f is { Value: "acme", Count: 1 });
    }

    [Fact]
    public async Task ObserverCursor_UnderTheConfiguredSchema_IsNotHeldByAnOpenWriterInAnotherSchema()
    {
        var defaultStore = await OracleTestDatabase.CreateFreshStoreAsync();
        var store = await FreshCustomSchemaStoreAsync();
        var claim = new ObserverClaimRequest(
            "obs", [JobState.Scheduled], WireName: null, Queue: null, "w1", MaxRows: 16, TimeSpan.FromMinutes(1), T0);
        Assert.Empty((await store.ClaimObserverDeliveriesAsync(claim)).Deliveries);

        await using var connection = new OracleConnection(BaseConnectionString);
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

    public Task InitializeAsync() => Task.CompletedTask;

    // Drop the custom-schema user at end of suite so bw_alt and every object it owns do not linger in the
    // shared container.
    public Task DisposeAsync() => OracleTestDatabase.DropUserAsync(Schema);
}
