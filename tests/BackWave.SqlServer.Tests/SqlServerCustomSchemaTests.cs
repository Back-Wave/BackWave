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
