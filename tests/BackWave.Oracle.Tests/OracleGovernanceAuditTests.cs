using BackWave.Storage;
using Oracle.ManagedDataAccess.Client;

namespace BackWave.Oracle.Tests;

/// <summary>
/// The Oracle governance audit beyond the Conformance clauses: the export claim stops at the audit commit horizon
/// below an open record, a write into an ended transaction holds no horizon, and the decision, the approval use,
/// and the purge keep their checks against writers on other connections. Oracle has no shared row lock, so a
/// decision holds the epoch table in SHARE mode and the job row FOR UPDATE; the races below fail without them.
/// </summary>
[Collection("oracle")]
public sealed class OracleGovernanceAuditTests
{
    private static readonly DateTimeOffset T0 = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
    private static readonly TimeSpan Window = TimeSpan.FromDays(10);
    private static readonly TimeSpan NoWait = TimeSpan.FromSeconds(10);

    [Fact]
    public async Task TheAuditCommitHorizon_HoldsTheExportBelowAnOpenRecord_AndExportsItOnceItCommits()
    {
        var store = await OracleTestDatabase.CreateFreshStoreAsync();
        Assert.Empty((await ClaimAsync(store)).Records);
        var (held, later) = (Record(), Record());
        await using var connection = await OracleTestDatabase.OpenAsync();
        await using (var transaction = (OracleTransaction)await connection.BeginTransactionAsync())
        {
            Assert.Equal([GovernanceWriteResult.Recorded], await store.AppendGovernanceRecordsAsync([held], T0, transaction));
            Assert.Equal([GovernanceWriteResult.Recorded], await store.AppendGovernanceRecordsAsync([later], T0).AsTask().WaitAsync(NoWait));

            Assert.Empty((await ClaimAsync(store).AsTask().WaitAsync(NoWait)).Records);
            await transaction.CommitAsync();
        }

        var claim = await ClaimAsync(store);
        Assert.Equal([held.RecordId, later.RecordId], claim.Records.Select(r => r.Record.RecordId));
    }

    [Fact]
    public async Task AWriteIntoAnEndedTransaction_Throws_AndHoldsNoHorizon()
    {
        var store = await OracleTestDatabase.CreateFreshStoreAsync();
        var slot = await LeaseSlotAsync(store);
        await using var first = await OracleTestDatabase.OpenAsync();
        await using var second = await OracleTestDatabase.OpenAsync();
        var committed = (OracleTransaction)await first.BeginTransactionAsync();
        await committed.CommitAsync();
        var rolledBack = (OracleTransaction)await second.BeginTransactionAsync();
        await rolledBack.RollbackAsync();

        foreach (var ended in new[] { committed, rolledBack })
        {
            await Assert.ThrowsAsync<ArgumentException>(async () => await store.AppendGovernanceRecordsAsync([Record()], T0, ended));
            await Assert.ThrowsAsync<ArgumentException>(async () => await store.RecordDecisionAsync(Decision(slot), T0, ended));
            await Assert.ThrowsAsync<ArgumentException>(async () => await store.PlaceGovernanceHoldAsync(Hold(), T0, ended));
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
        var store = await OracleTestDatabase.CreateFreshStoreAsync();
        var (holder, waiter) = (await LeaseSlotAsync(store), await LeaseSlotAsync(store));
        var approval = Guid.NewGuid();
        await using var connection = await OracleTestDatabase.OpenAsync();
        await using var transaction = (OracleTransaction)await connection.BeginTransactionAsync();
        Assert.Equal(
            GovernanceWriteResult.Recorded,
            await store.RecordDecisionAsync(Decision(holder) with { ApprovalId = approval }, T0, transaction));

        var other = Task.Run(async () => await store.RecordDecisionAsync(Decision(waiter) with { ApprovalId = approval }, T0));
        await OracleLockWaits.UntilBlockedByAsync(connection, other);
        await (commit ? transaction.CommitAsync() : transaction.RollbackAsync());

        Assert.Equal(commit ? GovernanceWriteResult.ApprovalUsed : GovernanceWriteResult.Recorded, await other.WaitAsync(NoWait));
    }

    [Fact]
    public async Task ADecision_WaitsForAnApplyInFlight_AndIsEpochMoved()
    {
        var store = await OracleTestDatabase.CreateFreshStoreAsync();
        var slot = await LeaseSlotAsync(store);
        await using var connection = await OracleTestDatabase.OpenAsync();
        await using var transaction = (OracleTransaction)await connection.BeginTransactionAsync();
        Assert.Equal(ControlApplyResult.Applied, await store.ApplyControlAsync(Control(), null, T0, transaction));

        var decision = Task.Run(async () => await store.RecordDecisionAsync(Decision(slot), T0));
        await OracleLockWaits.UntilBlockedByAsync(connection, decision);
        await transaction.CommitAsync();

        Assert.Equal(GovernanceWriteResult.EpochMoved, await decision.WaitAsync(NoWait));
        Assert.Empty(await store.ListGovernanceRecordsAsync(new GovernanceRecordQuery { ExecutionId = slot.JobId }));
    }

    [Fact]
    public async Task AnOpenDecision_HoldsTheEpoch_SoAnApplyWaitsForItsCommit()
    {
        var store = await OracleTestDatabase.CreateFreshStoreAsync();
        var slot = await LeaseSlotAsync(store);
        await using var connection = await OracleTestDatabase.OpenAsync();
        await using var transaction = (OracleTransaction)await connection.BeginTransactionAsync();
        Assert.Equal(GovernanceWriteResult.Recorded, await store.RecordDecisionAsync(Decision(slot), T0, transaction));

        var apply = Task.Run(async () => await store.ApplyControlAsync(Control(), null, T0));
        await OracleLockWaits.UntilBlockedByAsync(connection, apply);
        await transaction.CommitAsync();

        Assert.Equal(ControlApplyResult.Applied, await apply.WaitAsync(NoWait));
        Assert.Single(await store.ListGovernanceRecordsAsync(new GovernanceRecordQuery { ExecutionId = slot.JobId }));
    }

    [Fact]
    public async Task AnOpenDecision_DoesNotHoldBackADecisionOfAnotherSlot()
    {
        var store = await OracleTestDatabase.CreateFreshStoreAsync();
        var (first, second) = (await LeaseSlotAsync(store), await LeaseSlotAsync(store));
        await using var connection = await OracleTestDatabase.OpenAsync();
        await using var transaction = (OracleTransaction)await connection.BeginTransactionAsync();
        Assert.Equal(GovernanceWriteResult.Recorded, await store.RecordDecisionAsync(Decision(first), T0, transaction));

        Assert.Equal(GovernanceWriteResult.Recorded, await store.RecordDecisionAsync(Decision(second), T0).AsTask().WaitAsync(NoWait));
        await transaction.CommitAsync();
    }

    [Fact]
    public async Task ADecision_WaitsForALeaseChangeInFlight_AndIsAttemptNotLive()
    {
        var store = await OracleTestDatabase.CreateFreshStoreAsync();
        var slot = await LeaseSlotAsync(store);
        await using var connection = await OracleTestDatabase.OpenAsync();
        await using var transaction = (OracleTransaction)await connection.BeginTransactionAsync();
        await using (var expire = new OracleCommand(
            "UPDATE backwave.jobs SET state = 0, lease_owner = NULL, lease_expiry = NULL WHERE job_id = :jobId", connection))
        {
            expire.Transaction = transaction;
            expire.Parameters.Add(new OracleParameter("jobId", OracleDbType.Raw) { Value = slot.JobId.ToByteArray() });
            Assert.Equal(1, await expire.ExecuteNonQueryAsync());
        }

        var decision = Task.Run(async () => await store.RecordDecisionAsync(Decision(slot), T0));
        await OracleLockWaits.UntilBlockedByAsync(connection, decision);
        await transaction.CommitAsync();

        Assert.Equal(GovernanceWriteResult.AttemptNotLive, await decision.WaitAsync(NoWait));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ThePurge_LeavesTheDecisionOfARunUnderAnOpenAppend_WithoutWaiting(bool commit)
    {
        var store = await OracleTestDatabase.CreateFreshStoreAsync();
        var workflowId = Guid.NewGuid();
        var queue = $"audit-{workflowId:N}";
        Assert.Equal(WorkflowEnqueueResult.Ok, await store.EnqueueWorkflowAsync(
            new WorkflowDefinition { WorkflowId = workflowId, Members = [Job(queue)] }, T0));
        var member = Assert.Single(await store.ClaimAsync(new ClaimRequest("w1", [queue], 1, TimeSpan.FromMinutes(5), T0)));
        var allow = Decision(member);
        Assert.Equal(GovernanceWriteResult.Recorded, await store.RecordDecisionAsync(allow, T0));
        Assert.Equal(OutcomeResult.Applied, await store.ReportOutcomeAsync(member.JobId, "w1", member.Attempt, new JobOutcome.Success(), T0));
        await using var connection = await OracleTestDatabase.OpenAsync();
        await using var transaction = (OracleTransaction)await connection.BeginTransactionAsync();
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
        var store = await OracleTestDatabase.CreateFreshStoreAsync();
        var runId = Guid.NewGuid();
        var tenant = new RunAttribute("tenant", $"t-{runId:N}");
        await store.AppendGovernanceRecordsAsync([Record(runId) with { RunAttributes = [tenant] }], T0);
        var again = Record(runId) with { RunAttributes = [tenant] };
        await using var connection = await OracleTestDatabase.OpenAsync();
        await using var transaction = (OracleTransaction)await connection.BeginTransactionAsync();
        Assert.Equal([GovernanceWriteResult.Recorded], await store.AppendGovernanceRecordsAsync([again], T0 + 2 * Window, transaction));

        var purge = Task.Run(async () => await store.PurgeGovernanceRecordsAsync(T0 + Window, 500));
        await OracleLockWaits.UntilBlockedByAsync(connection, purge);
        await transaction.CommitAsync();

        Assert.Equal(1, await purge.WaitAsync(NoWait));
        Assert.Equal([tenant], Assert.Single(await store.ListGovernanceRecordsAsync(new GovernanceRecordQuery { RunId = runId })).Record.RunAttributes);
    }

    // A decision that names an approval again holds the approval row to its commit, so the purge of the old record
    // that names it waits for the row, and then keeps it for the new record.
    [Fact]
    public async Task ThePurge_KeepsAnApproval_ThatAnOpenDecisionNamesAgain()
    {
        var store = await OracleTestDatabase.CreateFreshStoreAsync();
        var (first, second, third) = (await LeaseSlotAsync(store), await LeaseSlotAsync(store), await LeaseSlotAsync(store));
        var (approval, action) = (Guid.NewGuid(), Guid.NewGuid());
        Assert.Equal(
            GovernanceWriteResult.Recorded,
            await store.RecordDecisionAsync(Decision(first) with { ApprovalId = approval, ActionId = action }, T0));
        Assert.Equal(OutcomeResult.Applied, await store.ReportOutcomeAsync(first.JobId, "w1", first.Attempt, new JobOutcome.Success(), T0));
        await using var connection = await OracleTestDatabase.OpenAsync();
        await using var transaction = (OracleTransaction)await connection.BeginTransactionAsync();
        Assert.Equal(
            GovernanceWriteResult.Recorded,
            await store.RecordDecisionAsync(Decision(second) with { ApprovalId = approval, ActionId = action }, T0, transaction));

        var purge = Task.Run(async () => await store.PurgeGovernanceRecordsAsync(T0 + Window, 500));
        await OracleLockWaits.UntilBlockedByAsync(connection, purge);
        await transaction.CommitAsync();

        Assert.Equal(1, await purge.WaitAsync(NoWait));
        Assert.Equal(GovernanceWriteResult.ApprovalUsed, await store.RecordDecisionAsync(Decision(third) with { ApprovalId = approval }, T0));
    }

    // The purge fences a decision of an indexed run by every segment of the run, so an open append to a later
    // segment keeps the decision until it ends, without a wait.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ThePurge_LeavesTheDecisionOfARunUnderAnOpenAppendToALaterSegment_WithoutWaiting(bool commit)
    {
        var store = await OracleTestDatabase.CreateFreshStoreAsync();
        var runId = Guid.NewGuid();
        var queue = $"audit-{runId:N}";
        Assert.Equal(WorkflowEnqueueResult.Ok, await store.StartRunAsync(
            new WorkflowDefinition { WorkflowId = runId, Members = [Job(queue)] },
            T0, Address(1), "state"u8.ToArray(), [new RunAttribute(RunAttribute.RunKey, runId.ToString("D"))]));
        var root = Assert.Single(await store.ClaimAsync(new ClaimRequest("w1", [queue], 1, TimeSpan.FromMinutes(5), T0)));
        var allow = Decision(root);
        Assert.Equal(GovernanceWriteResult.Recorded, await store.RecordDecisionAsync(allow, T0));
        var segment = Guid.NewGuid();
        Assert.Equal(WorkflowEnqueueResult.Ok, await store.ContinueRunAsync(
            new RunContinuation
            {
                RunId = runId,
                From = runId,
                Segment = new WorkflowDefinition { WorkflowId = segment, Members = [Job(queue)] },
                Attributes = [],
                States = [Address(1)],
                OutputAddress = Address(2),
                Output = "output"u8.ToArray(),
            },
            T0));
        var next = Assert.Single(await store.ClaimAsync(new ClaimRequest("w1", [queue], 1, TimeSpan.FromMinutes(5), T0)));
        foreach (var member in new[] { root, next })
        {
            Assert.Equal(OutcomeResult.Applied, await store.ReportOutcomeAsync(member.JobId, "w1", member.Attempt, new JobOutcome.Success(), T0));
        }
        await using var connection = await OracleTestDatabase.OpenAsync();
        await using var transaction = (OracleTransaction)await connection.BeginTransactionAsync();
        Assert.Equal(WorkflowEnqueueResult.Ok, await store.EnqueueWorkflowAsync(
            new WorkflowDefinition { WorkflowId = segment, Members = [Job(queue)], IsAppend = true }, T0, transaction));

        Assert.Equal(0, await store.PurgeGovernanceRecordsAsync(T0 + Window, 500).AsTask().WaitAsync(NoWait));
        await (commit ? transaction.CommitAsync() : transaction.RollbackAsync());

        Assert.Equal(commit ? 0 : 1, await store.PurgeGovernanceRecordsAsync(T0 + Window, 500));
        Assert.Equal(commit ? 1 : 0, (await store.ListGovernanceRecordsAsync(new GovernanceRecordQuery { RecordId = allow.RecordId })).Count);
    }

    [Fact]
    public void AGovernanceTextBoundWiderThanTheColumns_IsRejectedWhenTheStoreIsCreated()
    {
        var exception = Assert.Throws<ArgumentException>(() => new OracleJobStore(new OracleStoreOptions
        {
            ConnectionString = OracleTestDatabase.ConnectionString,
            Bounds = new StoreBounds { MaxGovernanceTextLength = 1_001 },
        }));
        Assert.Contains("MaxGovernanceTextLength", exception.Message);
        Assert.Contains("VARCHAR2(1000 CHAR)", exception.Message);
    }

    // A thousand characters of three UTF-8 bytes each: the bound in characters, and 3,000 bytes, within the
    // 4,000 bytes a VARCHAR2 column holds.
    [Fact]
    public async Task AGovernanceTextAtTheWidestBound_IsStoredWhole()
    {
        await OracleTestDatabase.CreateFreshStoreAsync();
        var store = new OracleJobStore(new OracleStoreOptions
        {
            ConnectionString = OracleTestDatabase.ConnectionString,
            Bounds = new StoreBounds { MaxGovernanceTextLength = 1_000 },
        });
        var record = Record() with { Actor = new string('語', 1_000), Capability = "" };

        Assert.Equal([GovernanceWriteResult.Recorded], await store.AppendGovernanceRecordsAsync([record], T0));

        var stored = Assert.Single(await store.ListGovernanceRecordsAsync(new GovernanceRecordQuery { RecordId = record.RecordId })).Record;
        Assert.Equal((record.Actor, ""), (stored.Actor, stored.Capability));
    }

    private static ValueTask<GovernanceExportClaim> ClaimAsync(OracleJobStore store)
        => store.ClaimGovernanceExportAsync(new GovernanceExportClaimRequest("siem", "w1", 10, TimeSpan.FromSeconds(30), T0));

    private static async Task<JobRecord> LeaseSlotAsync(OracleJobStore store)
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

    private static byte[] Address(byte seed) => Enumerable.Repeat(seed, StateBlobAddress.Length).ToArray();

    private static NewJob Job(string queue) => new(Guid.NewGuid(), "audit-probe", "{}"u8.ToArray(), queue, T0);
}
