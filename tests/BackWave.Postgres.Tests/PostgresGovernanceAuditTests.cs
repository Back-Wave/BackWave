using BackWave.Storage;
using Npgsql;

namespace BackWave.Postgres.Tests;

/// <summary>
/// The Postgres governance audit beyond the Conformance clauses: the export claim stops at the audit commit
/// horizon below an open record, a write into an ended transaction holds no horizon, and the decision, the
/// approval use, and the purge keep their checks against writers on other connections.
/// </summary>
[Collection("postgres")]
public sealed class PostgresGovernanceAuditTests
{
    private const string Writer = "governance-audit-writer";
    private static readonly DateTimeOffset T0 = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
    private static readonly TimeSpan Window = TimeSpan.FromDays(10);
    private static readonly TimeSpan NoWait = TimeSpan.FromSeconds(10);

    [Fact]
    public async Task TheExportClaim_NeverPassesAnOpenRecord_AndGetsItOnceItCommits()
    {
        await using var store = await PostgresTestDatabase.CreateFreshStoreAsync();
        Assert.Empty((await ClaimAsync(store)).Records);
        var (held, later) = (Record(), Record());
        await using var connection = await OpenAsync();
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            Assert.Equal([GovernanceWriteResult.Recorded], await store.AppendGovernanceRecordsAsync([held], T0, transaction));
            Assert.Equal([GovernanceWriteResult.Recorded], await store.AppendGovernanceRecordsAsync([later], T0));

            Assert.Empty((await ClaimAsync(store)).Records);
            await transaction.CommitAsync();
        }

        var claim = await ClaimAsync(store);
        Assert.Equal([held.RecordId, later.RecordId], claim.Records.Select(r => r.Record.RecordId));
    }

    [Fact]
    public async Task AWriteIntoAnEndedTransaction_Throws_AndHoldsNoHorizon()
    {
        await using var store = await PostgresTestDatabase.CreateFreshStoreAsync();
        var slot = await LeaseSlotAsync(store);
        await using var first = await OpenAsync();
        await using var second = await OpenAsync();
        var committed = await first.BeginTransactionAsync();
        await committed.CommitAsync();
        var rolledBack = await second.BeginTransactionAsync();
        await rolledBack.RollbackAsync();

        foreach (var ended in new[] { committed, rolledBack })
        {
            await Assert.ThrowsAsync<InvalidOperationException>(async () => await store.AppendGovernanceRecordsAsync([Record()], T0, ended));
            await Assert.ThrowsAsync<InvalidOperationException>(async () => await store.RecordDecisionAsync(Decision(slot), T0, ended));
            await Assert.ThrowsAsync<InvalidOperationException>(async () => await store.PlaceGovernanceHoldAsync(Hold(), T0, ended));
        }
        var record = Record();
        await store.AppendGovernanceRecordsAsync([record], T0);

        Assert.Equal([record.RecordId], (await ClaimAsync(store)).Records.Select(r => r.Record.RecordId));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task OfTwoOpenDecisionsThatNameOneApprovalForTwoActions_AtMostOneCommits(bool commit)
    {
        await using var store = await PostgresTestDatabase.CreateFreshStoreAsync(applicationName: Writer);
        var (holder, waiter) = (await LeaseSlotAsync(store), await LeaseSlotAsync(store));
        var approval = Guid.NewGuid();
        await using var connection = await OpenAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        Assert.Equal(
            GovernanceWriteResult.Recorded,
            await store.RecordDecisionAsync(Decision(holder) with { ApprovalId = approval }, T0, transaction));

        var other = Task.Run(async () => await store.RecordDecisionAsync(Decision(waiter) with { ApprovalId = approval }, T0));
        await PostgresTestDatabase.WaitForLockWaitAsync(Writer);
        await (commit ? transaction.CommitAsync() : transaction.RollbackAsync());

        Assert.Equal(commit ? GovernanceWriteResult.ApprovalUsed : GovernanceWriteResult.Recorded, await other);
    }

    [Fact]
    public async Task ADecision_WaitsForAnApplyInFlight_AndIsEpochMoved()
    {
        await using var store = await PostgresTestDatabase.CreateFreshStoreAsync(applicationName: Writer);
        var slot = await LeaseSlotAsync(store);
        await using var connection = await OpenAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        Assert.Equal(ControlApplyResult.Applied, await store.ApplyControlAsync(Control(), null, T0, transaction));

        var decision = Task.Run(async () => await store.RecordDecisionAsync(Decision(slot), T0));
        await PostgresTestDatabase.WaitForLockWaitAsync(Writer);
        await transaction.CommitAsync();

        Assert.Equal(GovernanceWriteResult.EpochMoved, await decision);
        Assert.Empty(await store.ListGovernanceRecordsAsync(new GovernanceRecordQuery { ExecutionId = slot.JobId }));
    }

    [Fact]
    public async Task AnOpenDecision_HoldsTheEpoch_SoAnApplyWaitsForItsCommit()
    {
        await using var store = await PostgresTestDatabase.CreateFreshStoreAsync(applicationName: Writer);
        var slot = await LeaseSlotAsync(store);
        await using var connection = await OpenAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        Assert.Equal(GovernanceWriteResult.Recorded, await store.RecordDecisionAsync(Decision(slot), T0, transaction));

        var apply = Task.Run(async () => await store.ApplyControlAsync(Control(), null, T0));
        await PostgresTestDatabase.WaitForLockWaitAsync(Writer);
        await transaction.CommitAsync();

        Assert.Equal(ControlApplyResult.Applied, await apply);
        Assert.Single(await store.ListGovernanceRecordsAsync(new GovernanceRecordQuery { ExecutionId = slot.JobId }));
    }

    [Fact]
    public async Task ADecision_WaitsForALeaseChangeInFlight_AndIsAttemptNotLive()
    {
        await using var store = await PostgresTestDatabase.CreateFreshStoreAsync(applicationName: Writer);
        var slot = await LeaseSlotAsync(store);
        await using var connection = await OpenAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        await using (var expire = new NpgsqlCommand(
            "UPDATE backwave.jobs SET state = 0, lease_owner = NULL, lease_expiry = NULL WHERE job_id = @jobId", connection, transaction))
        {
            expire.Parameters.AddWithValue("jobId", slot.JobId);
            Assert.Equal(1, await expire.ExecuteNonQueryAsync());
        }

        var decision = Task.Run(async () => await store.RecordDecisionAsync(Decision(slot), T0));
        await PostgresTestDatabase.WaitForLockWaitAsync(Writer);
        await transaction.CommitAsync();

        Assert.Equal(GovernanceWriteResult.AttemptNotLive, await decision);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ThePurge_LeavesTheDecisionOfARunUnderAnOpenAppend_WithoutWaiting(bool commit)
    {
        await using var store = await PostgresTestDatabase.CreateFreshStoreAsync();
        var workflowId = Guid.NewGuid();
        var queue = $"audit-{workflowId:N}";
        Assert.Equal(WorkflowEnqueueResult.Ok, await store.EnqueueWorkflowAsync(
            new WorkflowDefinition { WorkflowId = workflowId, Members = [Job(queue)] }, T0));
        var member = Assert.Single(await store.ClaimAsync(new ClaimRequest("w1", [queue], 1, TimeSpan.FromMinutes(5), T0)));
        var allow = Decision(member);
        Assert.Equal(GovernanceWriteResult.Recorded, await store.RecordDecisionAsync(allow, T0));
        Assert.Equal(OutcomeResult.Applied, await store.ReportOutcomeAsync(member.JobId, "w1", member.Attempt, new JobOutcome.Success(), T0));
        await using var connection = await OpenAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        Assert.Equal(WorkflowEnqueueResult.Ok, await store.EnqueueWorkflowAsync(
            new WorkflowDefinition { WorkflowId = workflowId, Members = [Job(queue)], IsAppend = true }, T0, transaction));

        Assert.Equal(0, await store.PurgeGovernanceRecordsAsync(T0 + Window, 500).AsTask().WaitAsync(NoWait));
        await (commit ? transaction.CommitAsync() : transaction.RollbackAsync());

        Assert.Equal(commit ? 0 : 1, await store.PurgeGovernanceRecordsAsync(T0 + Window, 500));
        Assert.Equal(commit ? 1 : 0, (await store.ListGovernanceRecordsAsync(new GovernanceRecordQuery { RecordId = allow.RecordId })).Count);
    }

    [Fact]
    public async Task ThePurge_KeepsTheRunAttributes_ThatAnOpenWriteNamesAgain()
    {
        await using var store = await PostgresTestDatabase.CreateFreshStoreAsync(applicationName: Writer);
        var runId = Guid.NewGuid();
        var tenant = new RunAttribute("tenant", $"t-{runId:N}");
        await store.AppendGovernanceRecordsAsync([Record(runId) with { RunAttributes = [tenant] }], T0);
        var again = Record(runId) with { RunAttributes = [tenant] };
        await using var connection = await OpenAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        Assert.Equal([GovernanceWriteResult.Recorded], await store.AppendGovernanceRecordsAsync([again], T0 + 2 * Window, transaction));

        var purge = Task.Run(async () => await store.PurgeGovernanceRecordsAsync(T0 + Window, 500));
        await PostgresTestDatabase.WaitForLockWaitAsync(Writer);
        await transaction.CommitAsync();

        Assert.Equal(1, await purge);
        Assert.Equal([tenant], Assert.Single(await store.ListGovernanceRecordsAsync(new GovernanceRecordQuery { RunId = runId })).Record.RunAttributes);
    }

    private static ValueTask<GovernanceExportClaim> ClaimAsync(PostgresJobStore store)
        => store.ClaimGovernanceExportAsync(new GovernanceExportClaimRequest("siem", "w1", 10, TimeSpan.FromSeconds(30), T0));

    private static async Task<JobRecord> LeaseSlotAsync(PostgresJobStore store)
    {
        var job = Job($"audit-{Guid.NewGuid():N}");
        Assert.Equal(EnqueueResult.Ok, await store.EnqueueAsync(job, T0));
        return Assert.Single(await store.ClaimAsync(new ClaimRequest("w1", [job.Queue], 1, TimeSpan.FromMinutes(5), T0)));
    }

    private static GovernanceRecord Record(Guid? runId = null) => new()
    {
        RecordId = Guid.NewGuid(),
        Kind = GovernanceRecordKind.GrantChange,
        RunId = runId,
        ActorKind = GovernanceActorKind.Application,
        Actor = "alice",
    };

    private static GovernanceRecord Decision(JobRecord slot) => new()
    {
        RecordId = GovernanceRecordIds.Derive(slot.JobId, GovernanceRecordKind.EffectDecision, slot.Attempt),
        Kind = GovernanceRecordKind.EffectDecision,
        RunId = slot.WorkflowId,
        ExecutionId = slot.JobId,
        Attempt = slot.Attempt,
        ActionId = slot.JobId,
        ActorKind = GovernanceActorKind.Agent,
        Decision = GovernanceDecision.Allow,
        ControlEpoch = 0,
    };

    private static GovernanceHold Hold() => new()
    {
        HoldId = Guid.NewGuid(),
        Scope = new GovernanceHoldScope.Capability("refund"),
        Actor = "alice",
        Reason = "incident",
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
    };

    private static NewJob Job(string queue) => new(Guid.NewGuid(), "audit-probe", "{}"u8.ToArray(), queue, T0);

    private static async Task<NpgsqlConnection> OpenAsync()
    {
        var connection = new NpgsqlConnection(PostgresTestDatabase.ConnectionString);
        await connection.OpenAsync();
        return connection;
    }
}
