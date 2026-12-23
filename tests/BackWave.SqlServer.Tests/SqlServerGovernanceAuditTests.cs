using System.Data;
using BackWave.Storage;
using Microsoft.Data.SqlClient;

namespace BackWave.SqlServer.Tests;

[Collection("sqlserver")]
public sealed class SqlServerGovernanceAuditTests
{
    private static readonly DateTimeOffset T0 = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
    private static readonly TimeSpan Window = TimeSpan.FromDays(10);
    private static readonly TimeSpan NoWait = TimeSpan.FromSeconds(30);

    [Fact]
    public async Task TheAuditCommitHorizon_HoldsTheExportBelowAnOpenRecord_AndExportsItOnceItCommits()
    {
        var store = await SqlServerTestDatabase.CreateFreshStoreAsync();
        Assert.Empty((await ClaimAsync(store)).Records);
        var (held, later) = (Record(), Record());
        await using var connection = await SqlServerTestDatabase.OpenAsync();
        await using (var transaction = (SqlTransaction)await connection.BeginTransactionAsync())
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
    public async Task AnOpenAuditRecord_DoesNotHoldBackTheObserverCursor()
    {
        var store = await SqlServerTestDatabase.CreateFreshStoreAsync();
        Assert.Empty((await ClaimObserverAsync(store)).Deliveries);
        var job = Job("default");
        await using var connection = await SqlServerTestDatabase.OpenAsync();
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync();
        Assert.Equal([GovernanceWriteResult.Recorded], await store.AppendGovernanceRecordsAsync([Record()], T0, transaction));

        Assert.Equal(EnqueueResult.Ok, await store.EnqueueAsync(job, T0).AsTask().WaitAsync(NoWait));
        var delivery = Assert.Single((await ClaimObserverAsync(store).AsTask().WaitAsync(NoWait)).Deliveries);
        await store.ReportObserverDeliveriesAsync(new ObserverDeliveryReport(
            "obs", "w1", [new ObserverDeliveryOutcome(delivery.Position, ObserverDeliveryDisposition.Delivered)], T0)).AsTask().WaitAsync(NoWait);

        Assert.Equal(job.JobId, delivery.JobId);
        Assert.Equal(delivery.Position, await store.GetObserverCursorAsync("obs"));
        await transaction.CommitAsync();
    }

    [Fact]
    public async Task AnOpenTransition_DoesNotHoldBackTheAuditExport()
    {
        var store = await SqlServerTestDatabase.CreateFreshStoreAsync();
        Assert.Empty((await ClaimAsync(store)).Records);
        var record = Record();
        await using var connection = await SqlServerTestDatabase.OpenAsync();
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync();
        Assert.Equal(EnqueueResult.Ok, await store.EnqueueAsync(Job("default"), T0, transaction));

        Assert.Equal([GovernanceWriteResult.Recorded], await store.AppendGovernanceRecordsAsync([record], T0).AsTask().WaitAsync(NoWait));

        Assert.Equal([record.RecordId], (await ClaimAsync(store).AsTask().WaitAsync(NoWait)).Records.Select(r => r.Record.RecordId));
        await transaction.CommitAsync();
    }

    [Fact]
    public async Task AWriteIntoAnEndedTransaction_Throws_AndHoldsNoHorizon()
    {
        var store = await SqlServerTestDatabase.CreateFreshStoreAsync();
        var slot = await LeaseSlotAsync(store);
        await using var first = await SqlServerTestDatabase.OpenAsync();
        await using var second = await SqlServerTestDatabase.OpenAsync();
        var committed = (SqlTransaction)await first.BeginTransactionAsync();
        await committed.CommitAsync();
        var rolledBack = (SqlTransaction)await second.BeginTransactionAsync();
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
        var store = await SqlServerTestDatabase.CreateFreshStoreAsync();
        var (holder, waiter) = (await LeaseSlotAsync(store), await LeaseSlotAsync(store));
        var approval = Guid.NewGuid();
        await using var connection = await SqlServerTestDatabase.OpenAsync();
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync();
        Assert.Equal(
            GovernanceWriteResult.Recorded,
            await store.RecordDecisionAsync(Decision(holder) with { ApprovalId = approval }, T0, transaction));

        var other = Task.Run(async () => await store.RecordDecisionAsync(Decision(waiter) with { ApprovalId = approval }, T0));
        await SqlServerLockWaits.UntilBlockedByAsync(connection, other);
        await (commit ? transaction.CommitAsync() : transaction.RollbackAsync());

        Assert.Equal(commit ? GovernanceWriteResult.ApprovalUsed : GovernanceWriteResult.Recorded, await other.WaitAsync(NoWait));
    }

    [Fact]
    public async Task ADecision_WaitsForAnApplyInFlight_AndIsEpochMoved()
    {
        var store = await SqlServerTestDatabase.CreateFreshStoreAsync();
        var slot = await LeaseSlotAsync(store);
        await using var connection = await SqlServerTestDatabase.OpenAsync();
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync();
        Assert.Equal(ControlApplyResult.Applied, await store.ApplyControlAsync(Control(), null, T0, transaction));

        var decision = Task.Run(async () => await store.RecordDecisionAsync(Decision(slot), T0));
        await SqlServerLockWaits.UntilBlockedByAsync(connection, decision);
        await transaction.CommitAsync();

        Assert.Equal(GovernanceWriteResult.EpochMoved, await decision.WaitAsync(NoWait));
        Assert.Empty(await store.ListGovernanceRecordsAsync(new GovernanceRecordQuery { ExecutionId = slot.JobId }));
    }

    [Fact]
    public async Task AnOpenDecision_HoldsTheEpoch_SoAnApplyWaitsForItsCommit()
    {
        var store = await SqlServerTestDatabase.CreateFreshStoreAsync();
        var slot = await LeaseSlotAsync(store);
        await using var connection = await SqlServerTestDatabase.OpenAsync();
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync();
        Assert.Equal(GovernanceWriteResult.Recorded, await store.RecordDecisionAsync(Decision(slot), T0, transaction));

        var apply = Task.Run(async () => await store.ApplyControlAsync(Control(), null, T0));
        await SqlServerLockWaits.UntilBlockedByAsync(connection, apply);
        await transaction.CommitAsync();

        Assert.Equal(ControlApplyResult.Applied, await apply.WaitAsync(NoWait));
        Assert.Single(await store.ListGovernanceRecordsAsync(new GovernanceRecordQuery { ExecutionId = slot.JobId }));
    }

    [Fact]
    public async Task AnOpenDecision_DoesNotHoldBackADecisionOfAnotherSlot()
    {
        var store = await SqlServerTestDatabase.CreateFreshStoreAsync();
        var (first, second) = (await LeaseSlotAsync(store), await LeaseSlotAsync(store));
        await using var connection = await SqlServerTestDatabase.OpenAsync();
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync();
        Assert.Equal(GovernanceWriteResult.Recorded, await store.RecordDecisionAsync(Decision(first), T0, transaction));

        Assert.Equal(GovernanceWriteResult.Recorded, await store.RecordDecisionAsync(Decision(second), T0).AsTask().WaitAsync(NoWait));
        await transaction.CommitAsync();
    }

    [Fact]
    public async Task ADecision_WaitsForALeaseChangeInFlight_AndIsAttemptNotLive()
    {
        var store = await SqlServerTestDatabase.CreateFreshStoreAsync();
        var slot = await LeaseSlotAsync(store);
        await using var connection = await SqlServerTestDatabase.OpenAsync();
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync();
        await using (var expire = new SqlCommand(
            "UPDATE backwave.jobs SET state = 0, lease_owner = NULL, lease_expiry = NULL WHERE job_id = @jobId", connection, transaction))
        {
            expire.Parameters.AddWithValue("jobId", slot.JobId);
            Assert.Equal(1, await expire.ExecuteNonQueryAsync());
        }

        var decision = Task.Run(async () => await store.RecordDecisionAsync(Decision(slot), T0));
        await SqlServerLockWaits.UntilBlockedByAsync(connection, decision);
        await transaction.CommitAsync();

        Assert.Equal(GovernanceWriteResult.AttemptNotLive, await decision.WaitAsync(NoWait));
    }

    [Fact]
    public async Task ADecisionThatWaitsForTheEpoch_HoldsNoLockOnItsJobRow()
    {
        var store = await SqlServerTestDatabase.CreateFreshStoreAsync();
        var slot = await LeaseSlotAsync(store);
        await using var connection = await SqlServerTestDatabase.OpenAsync();
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync();
        Assert.Equal(ControlApplyResult.Applied, await store.ApplyControlAsync(Control(), null, T0, transaction));

        var decision = Task.Run(async () => await store.RecordDecisionAsync(Decision(slot), T0));
        await SqlServerLockWaits.UntilBlockedByAsync(connection, decision);
        await using (var probe = new SqlConnection(new SqlConnectionStringBuilder(SqlServerTestDatabase.ConnectionString) { Pooling = false }.ConnectionString))
        {
            await probe.OpenAsync();
            await using var probing = (SqlTransaction)await probe.BeginTransactionAsync();
            await using var writeJob = new SqlCommand(
                "SET LOCK_TIMEOUT 0; UPDATE backwave.jobs SET attempt = attempt WHERE job_id = @id", probe, probing);
            writeJob.Parameters.AddWithValue("id", slot.JobId);
            Assert.Equal(1, await writeJob.ExecuteNonQueryAsync());
            await probing.RollbackAsync();
        }
        await transaction.CommitAsync();

        Assert.Equal(GovernanceWriteResult.EpochMoved, await decision.WaitAsync(NoWait));
    }

    [Fact]
    public async Task ADecision_TakesTheEpochBeforeTheJobRow_SoACancelAndALiftInFlightDoNotDeadlockWithIt()
    {
        await SqlServerTestDatabase.CreateFreshStoreAsync();
        var (paused, resume) = (NewSignal(), NewSignal());
        var store = new SqlServerJobStore(new SqlServerStoreOptions
        {
            ConnectionString = SqlServerTestDatabase.ConnectionString,
            FaultHook = async (name, _) =>
            {
                if (name == "governance-decision" && paused.TrySetResult())
                {
                    await resume.Task;
                }
            },
        });
        var control = Control() with { Verb = ControlVerb.Cancel };
        Assert.Equal(ControlApplyResult.Applied, await store.ApplyControlAsync(control, null, T0));
        var slot = await LeaseSlotAsync(store);
        await using var connection = await SqlServerTestDatabase.OpenAsync();
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync();

        var decision = Task.Run(async () => await store.RecordDecisionAsync(Decision(slot, epoch: 1), T0, transaction));
        await paused.Task.WaitAsync(NoWait);
        var cancel = Task.Run(async () => await store.CancelJobWhileActiveAsync(control.ControlId, slot.JobId, "sweeper", T0));
        await SqlServerLockWaits.UntilBlockedByAsync(connection, cancel);
        var lift = Task.Run(async () => await store.LiftControlAsync(control.ControlId, "bob", null, T0));
        await SqlServerLockWaits.UntilQueuedBehindAsync(connection, cancel, lift);
        resume.SetResult();

        var decided = await decision.WaitAsync(NoWait);
        await transaction.CommitAsync();
        var (cancelled, lifted) = (await cancel.WaitAsync(NoWait), await lift.WaitAsync(NoWait));
        Assert.Equal(
            (GovernanceWriteResult.Recorded, ControlCancelResult.Cancelled, ControlLiftResult.Lifted),
            (decided, cancelled, lifted));
    }

    // The epoch lock reads the latest committed row also in a SNAPSHOT transaction, so a decision there sees an
    // epoch that moved after its snapshot and stores nothing. An apply's UPDATE of a row changed after the snapshot
    // fails with 3960, which ends the caller's transaction.
    [Fact]
    public async Task InASnapshotTransaction_ADecisionAfterTheEpochMoved_IsEpochMoved_AndAnApplyFailsWith3960()
    {
        var store = await SqlServerTestDatabase.CreateFreshStoreAsync();
        await AllowSnapshotIsolationAsync();
        var slot = await LeaseSlotAsync(store);
        await using var connection = await SqlServerTestDatabase.OpenAsync();
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(IsolationLevel.Snapshot);
        await StartSnapshotAsync(connection, transaction);
        Assert.Equal(ControlApplyResult.Applied, await store.ApplyControlAsync(Control(), null, T0));

        Assert.Equal(GovernanceWriteResult.EpochMoved, await store.RecordDecisionAsync(Decision(slot, epoch: 0), T0, transaction));
        var conflict = await Assert.ThrowsAsync<SqlException>(async () => await store.ApplyControlAsync(Control(), null, T0, transaction));

        Assert.Equal(3960, conflict.Number);
        Assert.Equal(1, await store.ReadControlEpochAsync());
        Assert.Empty(await store.ListGovernanceRecordsAsync(new GovernanceRecordQuery { ExecutionId = slot.JobId }));
    }

    [Fact]
    public async Task InASnapshotTransaction_ADecisionUnderTheEpochThatMovedAfterTheSnapshot_IsRecorded()
    {
        var store = await SqlServerTestDatabase.CreateFreshStoreAsync();
        await AllowSnapshotIsolationAsync();
        var slot = await LeaseSlotAsync(store);
        await using var connection = await SqlServerTestDatabase.OpenAsync();
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(IsolationLevel.Snapshot);
        await StartSnapshotAsync(connection, transaction);
        Assert.Equal(ControlApplyResult.Applied, await store.ApplyControlAsync(Control(), null, T0));

        Assert.Equal(GovernanceWriteResult.Recorded, await store.RecordDecisionAsync(Decision(slot, epoch: 1), T0, transaction));
        await transaction.CommitAsync();

        Assert.Single(await store.ListGovernanceRecordsAsync(new GovernanceRecordQuery { ExecutionId = slot.JobId }));
    }

    [Theory]
    [InlineData(IsolationLevel.ReadCommitted)]
    [InlineData(IsolationLevel.RepeatableRead)]
    [InlineData(IsolationLevel.Serializable)]
    public async Task ADecisionAndAnApply_InACallersTransaction_CommitWithIt(IsolationLevel isolation)
    {
        var store = await SqlServerTestDatabase.CreateFreshStoreAsync();
        var slot = await LeaseSlotAsync(store);
        var control = Control();
        await using var connection = await SqlServerTestDatabase.OpenAsync();
        await using (var transaction = (SqlTransaction)await connection.BeginTransactionAsync(isolation))
        {
            Assert.Equal(GovernanceWriteResult.Recorded, await store.RecordDecisionAsync(Decision(slot, epoch: 0), T0, transaction));
            Assert.Equal(ControlApplyResult.Applied, await store.ApplyControlAsync(control, null, T0, transaction));
            await transaction.CommitAsync();
        }

        Assert.Single(await store.ListGovernanceRecordsAsync(new GovernanceRecordQuery { ExecutionId = slot.JobId }));
        Assert.Equal(1, (await store.GetControlAsync(control.ControlId))!.Epoch);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ThePurge_LeavesTheDecisionOfARunUnderAnOpenAppend_WithoutWaiting(bool commit)
    {
        var store = await SqlServerTestDatabase.CreateFreshStoreAsync();
        var workflowId = Guid.NewGuid();
        var queue = $"audit-{workflowId:N}";
        Assert.Equal(WorkflowEnqueueResult.Ok, await store.EnqueueWorkflowAsync(
            new WorkflowDefinition { WorkflowId = workflowId, Members = [Job(queue)] }, T0));
        var member = Assert.Single(await store.ClaimAsync(new ClaimRequest("w1", [queue], 1, TimeSpan.FromMinutes(5), T0)));
        var allow = Decision(member);
        Assert.Equal(GovernanceWriteResult.Recorded, await store.RecordDecisionAsync(allow, T0));
        Assert.Equal(OutcomeResult.Applied, await store.ReportOutcomeAsync(member.JobId, "w1", member.Attempt, new JobOutcome.Success(), T0));
        await using var connection = await SqlServerTestDatabase.OpenAsync();
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync();
        Assert.Equal(WorkflowEnqueueResult.Ok, await store.EnqueueWorkflowAsync(
            new WorkflowDefinition { WorkflowId = workflowId, Members = [Job(queue)], IsAppend = true }, T0, transaction));

        Assert.Equal(0, await store.PurgeGovernanceRecordsAsync(T0 + Window, 500).AsTask().WaitAsync(NoWait));
        await (commit ? transaction.CommitAsync() : transaction.RollbackAsync());

        Assert.Equal(commit ? 0 : 1, await store.PurgeGovernanceRecordsAsync(T0 + Window, 500));
        Assert.Equal(commit ? 1 : 0, (await store.ListGovernanceRecordsAsync(new GovernanceRecordQuery { RecordId = allow.RecordId })).Count);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ThePurge_LeavesTheDecisionOfARunUnderAnOpenAppendToAnotherSegment_WithoutWaiting(bool commit)
    {
        var store = await SqlServerTestDatabase.CreateFreshStoreAsync();
        var (runId, segment) = (Guid.NewGuid(), Guid.NewGuid());
        var queue = $"audit-{runId:N}";
        RunAttribute[] ofTheRun = [new RunAttribute(RunAttribute.RunKey, runId.ToString("D"))];
        Assert.Equal(WorkflowEnqueueResult.Ok, await store.StartRunAsync(
            new WorkflowDefinition { WorkflowId = runId, Members = [Job(queue)] }, T0, Address(1), "state"u8.ToArray(), ofTheRun));
        var root = Assert.Single(await store.ClaimAsync(new ClaimRequest("w1", [queue], 1, TimeSpan.FromMinutes(5), T0)));
        var allow = Decision(root);
        Assert.Equal(GovernanceWriteResult.Recorded, await store.RecordDecisionAsync(allow, T0));
        Assert.Equal(WorkflowEnqueueResult.Ok, await store.StartRunAsync(
            new WorkflowDefinition { WorkflowId = segment, Members = [Job(queue)] }, T0, Address(2), "state"u8.ToArray(), ofTheRun));
        var next = Assert.Single(await store.ClaimAsync(new ClaimRequest("w1", [queue], 1, TimeSpan.FromMinutes(5), T0)));
        foreach (var member in new[] { root, next })
        {
            Assert.Equal(OutcomeResult.Applied, await store.ReportOutcomeAsync(member.JobId, "w1", member.Attempt, new JobOutcome.Success(), T0));
        }
        await using var connection = await SqlServerTestDatabase.OpenAsync();
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync();
        Assert.Equal(WorkflowEnqueueResult.Ok, await store.EnqueueWorkflowAsync(
            new WorkflowDefinition { WorkflowId = segment, Members = [Job(queue)], IsAppend = true }, T0, transaction));

        Assert.Equal(0, await store.PurgeGovernanceRecordsAsync(T0 + Window, 500).AsTask().WaitAsync(NoWait));
        await (commit ? transaction.CommitAsync() : transaction.RollbackAsync());

        Assert.Equal(commit ? 0 : 1, await store.PurgeGovernanceRecordsAsync(T0 + Window, 500));
        Assert.Equal(commit ? 1 : 0, (await store.ListGovernanceRecordsAsync(new GovernanceRecordQuery { RecordId = allow.RecordId })).Count);
    }

    // A DELETE reads the other tables at the snapshot of its first read. So a DELETE that met an open write's side
    // row only after it had read for an earlier row would not see that write once it commits.
    [Fact]
    public async Task ThePurge_KeepsTheRunAttributes_ThatAnOpenWriteNamesAgain()
    {
        var store = await SqlServerTestDatabase.CreateFreshStoreAsync();
        var runId = Guid.NewGuid();
        var (early, tenant) = (new RunAttribute("a-early", "x"), new RunAttribute("tenant", $"t-{runId:N}"));
        await store.AppendGovernanceRecordsAsync([Record(runId) with { RunAttributes = [early, tenant] }], T0);
        var again = Record(runId) with { RunAttributes = [tenant] };
        await using var connection = await SqlServerTestDatabase.OpenAsync();
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync();
        Assert.Equal([GovernanceWriteResult.Recorded], await store.AppendGovernanceRecordsAsync([again], T0 + 2 * Window, transaction));

        var purge = Task.Run(async () => await store.PurgeGovernanceRecordsAsync(T0 + Window, 500));
        await SqlServerLockWaits.UntilBlockedByAsync(connection, purge);
        await transaction.CommitAsync();

        Assert.Equal(1, await purge.WaitAsync(NoWait));
        Assert.Equal(
            [early, tenant],
            Assert.Single(await store.ListGovernanceRecordsAsync(new GovernanceRecordQuery { RunId = runId })).Record.RunAttributes);
    }

    // The purge deletes a run's attribute rows by exact text, so a value that an open append adds with a trailing
    // space is another row, which the purge neither waits for nor deletes.
    [Fact]
    public async Task ThePurge_KeepsARunAttributeThatDiffersByATrailingSpace_ThatAnOpenWriteAdds()
    {
        var store = await SqlServerTestDatabase.CreateFreshStoreAsync();
        var runId = Guid.NewGuid();
        var tenant = new RunAttribute("tenant", $"t-{runId:N}");
        var spaced = new RunAttribute("tenant", $"t-{runId:N} ");
        await store.AppendGovernanceRecordsAsync([Record(runId) with { RunAttributes = [tenant] }], T0);
        await using var connection = await SqlServerTestDatabase.OpenAsync();
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync();
        Assert.Equal(
            [GovernanceWriteResult.Recorded],
            await store.AppendGovernanceRecordsAsync([Record(runId) with { RunAttributes = [spaced] }], T0 + 2 * Window, transaction));

        var purge = Task.Run(async () => await store.PurgeGovernanceRecordsAsync(T0 + Window, 500));
        await SqlServerLockWaits.UntilDoneOrBlockedByAsync(connection, purge);
        await transaction.CommitAsync();

        Assert.Equal(1, await purge.WaitAsync(NoWait));
        Assert.Equal(
            [spaced],
            Assert.Single(await store.ListGovernanceRecordsAsync(new GovernanceRecordQuery { RunId = runId })).Record.RunAttributes);
    }

    [Fact]
    public async Task ThePurge_HoldingARunsAttributes_DoesNotWaitForTheOpenRecordOfAnAppendThatWaitsForThem()
    {
        await SqlServerTestDatabase.CreateFreshStoreAsync();
        var (paused, resume) = (NewSignal(), NewSignal());
        var store = new SqlServerJobStore(new SqlServerStoreOptions
        {
            ConnectionString = SqlServerTestDatabase.ConnectionString,
            FaultHook = async (name, _) =>
            {
                if (name == "governance-purge" && paused.TrySetResult())
                {
                    await resume.Task;
                }
            },
        });
        var runId = Guid.NewGuid();
        var tenant = new RunAttribute("tenant", $"t-{runId:N}");
        await store.AppendGovernanceRecordsAsync([Record(runId) with { RunAttributes = [tenant] }], T0);
        var purge = Task.Run(async () => await store.PurgeGovernanceRecordsAsync(T0 + Window, 500));
        await paused.Task.WaitAsync(NoWait);
        await using var connection = await SqlServerTestDatabase.OpenAsync();
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync();

        var append = Task.Run(async () =>
            await store.AppendGovernanceRecordsAsync([Record(runId) with { RunAttributes = [tenant] }], T0 + 2 * Window, transaction));
        await SqlServerLockWaits.UntilWaitsAsync(connection, append);
        resume.SetResult();

        Assert.Equal([GovernanceWriteResult.Recorded], await append.WaitAsync(NoWait));
        Assert.Equal(1, await purge.WaitAsync(NoWait));
        await transaction.CommitAsync();
        Assert.Equal([tenant], Assert.Single(await store.ListGovernanceRecordsAsync(new GovernanceRecordQuery { RunId = runId })).Record.RunAttributes);
    }

    // A DELETE that met the held approval row only after it had read for one that sorts first would miss the
    // decision.
    [Fact]
    public async Task ThePurge_KeepsAnApproval_ThatAnOpenDecisionNamesAgain()
    {
        var store = await SqlServerTestDatabase.CreateFreshStoreAsync();
        var (early, first, second, third) =
            (await LeaseSlotAsync(store), await LeaseSlotAsync(store), await LeaseSlotAsync(store), await LeaseSlotAsync(store));
        Guid[] approvals = [.. new[] { Guid.NewGuid(), Guid.NewGuid() }.Order()];
        var (approval, action) = (approvals[1], Guid.NewGuid());
        foreach (var (slot, decision) in new[]
        {
            (early, Decision(early) with { ApprovalId = approvals[0] }),
            (first, Decision(first) with { ApprovalId = approval, ActionId = action }),
        })
        {
            Assert.Equal(GovernanceWriteResult.Recorded, await store.RecordDecisionAsync(decision, T0));
            Assert.Equal(OutcomeResult.Applied, await store.ReportOutcomeAsync(slot.JobId, "w1", slot.Attempt, new JobOutcome.Success(), T0));
        }
        await using var connection = await SqlServerTestDatabase.OpenAsync();
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync();
        Assert.Equal(
            GovernanceWriteResult.Recorded,
            await store.RecordDecisionAsync(Decision(second) with { ApprovalId = approval, ActionId = action }, T0, transaction));

        var purge = Task.Run(async () => await store.PurgeGovernanceRecordsAsync(T0 + Window, 500));
        await SqlServerLockWaits.UntilBlockedByAsync(connection, purge);
        await transaction.CommitAsync();

        Assert.Equal(2, await purge.WaitAsync(NoWait));
        Assert.Equal(GovernanceWriteResult.ApprovalUsed, await store.RecordDecisionAsync(Decision(third) with { ApprovalId = approval }, T0));
    }

    [Fact]
    public async Task ThePurge_LooksPastKeptRecords_ToFillItsBatch()
    {
        var store = await SqlServerTestDatabase.CreateFreshStoreAsync();
        var capability = $"refund-{Guid.NewGuid():N}";
        GovernanceRecord[] kept = [.. Enumerable.Range(0, 3).Select(_ => Record() with { Capability = capability })];
        GovernanceRecord[] free = [.. Enumerable.Range(0, 3).Select(_ => Record())];
        await store.AppendGovernanceRecordsAsync([.. kept, .. free], T0);
        await store.PlaceGovernanceHoldAsync(Hold() with { Scope = new GovernanceHoldScope.Capability(capability) }, T0);

        Assert.Equal(2, await store.PurgeGovernanceRecordsAsync(T0 + Window, 2));
        Assert.Equal(1, await store.PurgeGovernanceRecordsAsync(T0 + Window, 2));

        var left = await store.ListGovernanceRecordsAsync(new GovernanceRecordQuery { Limit = 10 });
        Assert.Equal(kept.Select(r => r.RecordId), left.Select(r => r.Record.RecordId));
    }

    // SQL Server walks a record's related chain with a recursive query, so the walk follows a chain longer than its
    // default recursion limit of 100 and stops at a record it has met before.
    [Fact]
    public async Task ThePurge_WalksALongRelatedChain_AndStopsOnACycle()
    {
        var store = await SqlServerTestDatabase.CreateFreshStoreAsync();
        var capability = $"refund-{Guid.NewGuid():N}";
        var chain = new List<GovernanceRecord> { Record() with { Capability = capability } };
        for (var i = 0; i < 120; i++)
        {
            chain.Add(Record() with { RelatedId = chain[^1].RecordId });
        }
        var (a, b) = (Guid.NewGuid(), Guid.NewGuid());
        GovernanceRecord[] cycle = [Record() with { RecordId = a, RelatedId = b }, Record() with { RecordId = b, RelatedId = a }];
        await store.AppendGovernanceRecordsAsync([.. chain, .. cycle], T0);
        await store.PlaceGovernanceHoldAsync(Hold() with { Scope = new GovernanceHoldScope.Capability(capability) }, T0);

        Assert.Equal(2, await store.PurgeGovernanceRecordsAsync(T0 + Window, 500).AsTask().WaitAsync(NoWait));

        Assert.Equal(chain.Count, (await store.ListGovernanceRecordsAsync(new GovernanceRecordQuery { Limit = 200 })).Count);
    }

    [Fact]
    public void AGovernanceTextBoundWiderThanTheColumns_IsRejectedWhenTheStoreIsCreated()
    {
        var exception = Assert.Throws<ArgumentException>(() => new SqlServerJobStore(new SqlServerStoreOptions
        {
            ConnectionString = SqlServerTestDatabase.ConnectionString,
            Bounds = new StoreBounds { MaxGovernanceTextLength = 451 },
        }));
        Assert.Contains("MaxGovernanceTextLength", exception.Message);
        Assert.Contains("nvarchar(450)", exception.Message);
    }

    [Fact]
    public async Task AGovernanceTextAtTheWidestBound_IsStoredWhole()
    {
        await SqlServerTestDatabase.CreateFreshStoreAsync();
        var store = new SqlServerJobStore(new SqlServerStoreOptions
        {
            ConnectionString = SqlServerTestDatabase.ConnectionString,
            Bounds = new StoreBounds { MaxGovernanceTextLength = 450 },
        });
        var record = Record() with { Actor = new string('語', 450), Capability = new string('能', 450) };
        var exporter = new string('x', 450);

        Assert.Equal([GovernanceWriteResult.Recorded], await store.AppendGovernanceRecordsAsync([record], T0));

        var stored = Assert.Single(await store.ListGovernanceRecordsAsync(new GovernanceRecordQuery { RecordId = record.RecordId })).Record;
        Assert.Equal((record.Actor, record.Capability), (stored.Actor, stored.Capability));
        var claim = await store.ClaimGovernanceExportAsync(new GovernanceExportClaimRequest(exporter, "w1", 10, TimeSpan.FromSeconds(30), T0));
        Assert.Equal([record.RecordId], claim.Records.Select(r => r.Record.RecordId));
        Assert.Equal(exporter, Assert.Single(await store.ListGovernanceExportersAsync()).ExporterId);
    }

    // SQL Server ignores trailing spaces when it compares strings, also under the binary collation.
    [Fact]
    public async Task ExporterIdsThatDifferByATrailingSpace_AreTwoExporters_ToTheClaimTheReportAndTheRemove()
    {
        var store = await SqlServerTestDatabase.CreateFreshStoreAsync();
        var record = Record();
        await store.AppendGovernanceRecordsAsync([record], T0);
        var first = await store.ClaimGovernanceExportAsync(new GovernanceExportClaimRequest("siem", "w1", 10, TimeSpan.FromSeconds(30), T0));
        var through = Assert.Single(first.Records).Sequence;
        Assert.Equal(GovernanceExportReportResult.Applied, await store.ReportGovernanceExportAsync("siem", "w1", through, T0));

        var spaced = await store.ClaimGovernanceExportAsync(new GovernanceExportClaimRequest("siem ", "w2", 10, TimeSpan.FromSeconds(30), T0));

        Assert.True(spaced.Acquired);
        Assert.Equal([record.RecordId], spaced.Records.Select(r => r.Record.RecordId));
        Assert.Equal(
            [("siem", through, "w1"), ("siem ", 0L, "w2")],
            (await store.ListGovernanceExportersAsync())
                .Select(e => (e.ExporterId, e.Cursor, e.LeaseOwner))
                .OrderBy(e => e.ExporterId, StringComparer.Ordinal));
        Assert.True(await store.RemoveGovernanceExporterAsync("siem"));
        Assert.Equal("siem ", Assert.Single(await store.ListGovernanceExportersAsync()).ExporterId);
    }

    [Fact]
    public async Task RunAttributeValuesThatDifferByATrailingSpace_AreTwoAttributes_ToTheRecordAndTheQuery()
    {
        var store = await SqlServerTestDatabase.CreateFreshStoreAsync();
        var runId = Guid.NewGuid();
        var (plain, spaced) = (new RunAttribute("tenant", "acme"), new RunAttribute("tenant", "acme "));
        var (first, second) = (Record(runId) with { RunAttributes = [plain] }, Record(runId) with { RunAttributes = [spaced] });
        await store.AppendGovernanceRecordsAsync([first], T0);
        await store.AppendGovernanceRecordsAsync([second], T0);

        var stored = await store.ListGovernanceRecordsAsync(new GovernanceRecordQuery { RecordId = second.RecordId });
        Assert.Equal([plain, spaced], Assert.Single(stored).Record.RunAttributes.OrderBy(a => a.Value, StringComparer.Ordinal));
        Assert.Equal(
            [first.RecordId, second.RecordId],
            (await store.ListGovernanceRecordsAsync(new GovernanceRecordQuery { Attributes = [spaced] })).Select(r => r.Record.RecordId));
    }

    // A fault after the release's update, such as a cancel before its result is read, rolls the release back to its
    // savepoint, so a caller that catches it and commits keeps the hold placed.
    [Fact]
    public async Task AHoldReleaseInACallersTransactionThatFailsAfterItsUpdate_LeavesTheHoldPlaced()
    {
        await SqlServerTestDatabase.CreateFreshStoreAsync();
        var store = new SqlServerJobStore(new SqlServerStoreOptions
        {
            ConnectionString = SqlServerTestDatabase.ConnectionString,
            FaultHook = (name, _) => name == "governance-hold-release" ? throw new InvalidOperationException("planted") : Task.CompletedTask,
        });
        var hold = Hold();
        Assert.Equal(GovernanceHoldPlaceResult.Placed, await store.PlaceGovernanceHoldAsync(hold, T0));
        await using var connection = await SqlServerTestDatabase.OpenAsync();
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync();

        await Assert.ThrowsAsync<InvalidOperationException>(async () => await store.ReleaseGovernanceHoldAsync(hold.HoldId, "bob", T0, transaction));
        await transaction.CommitAsync();

        Assert.Null((await store.GetGovernanceHoldAsync(hold.HoldId))!.ReleasedAt);
    }

    // In a SNAPSHOT transaction a place of a hold id that another transaction placed after the snapshot fails its insert
    // on the key, and the read of the stored hold must see that hold, not the snapshot.
    [Fact]
    public async Task AHoldPlaceInASnapshotTransaction_ThatLosesItsKeyToAHoldPlacedAfterTheSnapshot_IsAlreadyPresent()
    {
        var store = await SqlServerTestDatabase.CreateFreshStoreAsync();
        await AllowSnapshotIsolationAsync();
        var hold = Hold();
        await using var connection = await SqlServerTestDatabase.OpenAsync();
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(IsolationLevel.Snapshot);
        await StartSnapshotAsync(connection, transaction);
        Assert.Equal(GovernanceHoldPlaceResult.Placed, await store.PlaceGovernanceHoldAsync(hold, T0));

        Assert.Equal(GovernanceHoldPlaceResult.AlreadyPresent, await store.PlaceGovernanceHoldAsync(hold, T0, transaction));
        await transaction.CommitAsync();
    }

    private static ValueTask<GovernanceExportClaim> ClaimAsync(SqlServerJobStore store)
        => store.ClaimGovernanceExportAsync(new GovernanceExportClaimRequest("siem", "w1", 10, TimeSpan.FromSeconds(30), T0));

    private static ValueTask<ObserverClaim> ClaimObserverAsync(SqlServerJobStore store)
        => store.ClaimObserverDeliveriesAsync(
            new ObserverClaimRequest("obs", [JobState.Scheduled], null, null, "w1", 16, TimeSpan.FromSeconds(30), T0));

    // A SNAPSHOT transaction takes its snapshot at its first read.
    private static async Task StartSnapshotAsync(SqlConnection connection, SqlTransaction transaction)
    {
        await using var read = new SqlCommand("SELECT count(*) FROM backwave.agent_control_epoch", connection, transaction);
        await read.ExecuteScalarAsync();
    }

    private static async Task AllowSnapshotIsolationAsync()
    {
        await using var connection = await SqlServerTestDatabase.OpenAsync();
        await using var allow = new SqlCommand(
            """
            IF (SELECT snapshot_isolation_state FROM sys.databases WHERE database_id = DB_ID()) <> 1
                ALTER DATABASE CURRENT SET ALLOW_SNAPSHOT_ISOLATION ON;
            """,
            connection);
        await allow.ExecuteNonQueryAsync();
    }

    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private static async Task<JobRecord> LeaseSlotAsync(SqlServerJobStore store)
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

    private static GovernanceRecord Decision(JobRecord slot, long epoch = 0) => new()
    {
        RecordId = GovernanceRecordIds.Derive(slot.JobId, GovernanceRecordKind.EffectDecision, slot.Attempt),
        Kind = GovernanceRecordKind.EffectDecision,
        RunId = slot.WorkflowId,
        ExecutionId = slot.JobId,
        Attempt = slot.Attempt,
        ActionId = slot.JobId,
        ActorKind = GovernanceActorKind.Agent,
        Decision = GovernanceDecision.Allow,
        ControlEpoch = epoch,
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
