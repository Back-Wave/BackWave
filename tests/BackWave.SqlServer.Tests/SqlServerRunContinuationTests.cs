using BackWave.Storage;
using Microsoft.Data.SqlClient;

namespace BackWave.SqlServer.Tests;

/// <summary>
/// The SQL Server run continuation beyond the Conformance clauses: every op of a run waits on one lock in every segment
/// of the run, its inbox row. So a decision in a later segment waits for an open post to the run, a continuation
/// waits for an open post or run-scoped budget set and moves its signal or budget, a run-scoped budget set that
/// names the old segment waits for an open continuation and lands on the new one, and the retention sweep skips a
/// segment of a run under an open post without waiting. Each test uses its own queue.
/// </summary>
[Collection("sqlserver")]
public sealed class SqlServerRunContinuationTests
{
    private const string WaitKey = "approve";
    private static readonly DateTimeOffset T0 = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    // Longer than any call here takes when it does not wait on a lock. The server may run under emulation.
    private static readonly TimeSpan NoWait = TimeSpan.FromSeconds(60);

    [Fact]
    public async Task ADecisionInALaterSegment_WaitsForAnOpenPostToTheRun_AndClaimsItsSignal()
    {
        var store = await SqlServerTestDatabase.CreateFreshStoreAsync();
        var run = await StartRunAsync(store);
        var (segment, root) = await ContinueAsync(store, run, run.RunId);
        await using var connection = await SqlServerTestDatabase.OpenAsync();
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync();
        var signal = Signal(run.RunId, "open");
        Assert.Equal(SignalPostResult.Posted, await store.PostSignalAsync(signal, T0, transaction));

        var decision = Task.Run(async () => await store.DecideAsync(Wait(segment, root.JobId), T0));
        await SqlServerLockWaits.UntilBlockedByAsync(connection, decision);
        await transaction.CommitAsync();

        Assert.Equal(signal.SignalId, Assert.IsType<WaitDecision.Claimed>(await decision.WaitAsync(NoWait)).Signal.SignalId);
    }

    [Fact]
    public async Task AContinuation_WaitsForAnOpenRunBudgetSet_AndMovesTheBudget()
    {
        var store = await SqlServerTestDatabase.CreateFreshStoreAsync();
        var run = await StartRunAsync(store);
        var budget = RunBudget(run);
        await using var connection = await SqlServerTestDatabase.OpenAsync();
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync();
        Assert.Equal(BudgetSetResult.Created, await store.SetBudgetAsync(budget, null, T0, transaction));

        var segment = Guid.NewGuid();
        var continuation = Task.Run(async () => await store.ContinueRunAsync(Continuation(run, run.RunId, segment), T0));
        await SqlServerLockWaits.UntilBlockedByAsync(connection, continuation);
        await transaction.CommitAsync();

        Assert.Equal(WorkflowEnqueueResult.Ok, await continuation.WaitAsync(NoWait));
        Assert.Equal(segment, Assert.Single(await store.GetBudgetsAsync([budget.BudgetKey])).WorkflowId);
    }

    [Fact]
    public async Task AContinuation_WaitsForAnOpenPostToTheRun_AndMovesItsSignal()
    {
        var store = await SqlServerTestDatabase.CreateFreshStoreAsync();
        var run = await StartRunAsync(store);
        await using var connection = await SqlServerTestDatabase.OpenAsync();
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync();
        var signal = Signal(run.RunId, "open");
        Assert.Equal(SignalPostResult.Posted, await store.PostSignalAsync(signal, T0, transaction));

        var segment = Guid.NewGuid();
        var continuation = Task.Run(async () => await store.ContinueRunAsync(Continuation(run, run.RunId, segment), T0));
        await SqlServerLockWaits.UntilBlockedByAsync(connection, continuation);
        await transaction.CommitAsync();

        Assert.Equal(WorkflowEnqueueResult.Ok, await continuation.WaitAsync(NoWait));
        Assert.Equal(signal.SignalId, Assert.Single(await store.ListSignalsAsync(segment)).SignalId);
        Assert.Empty(await store.ListSignalsAsync(run.RunId));
    }

    // The set takes the run's inbox row before it reads the run's current segment, so it reads the segment after
    // the continuation commits.
    [Fact]
    public async Task ARunBudgetSetOnTheOldSegment_WaitsForAnOpenContinuation_AndLandsOnTheNewSegment()
    {
        var store = await SqlServerTestDatabase.CreateFreshStoreAsync();
        var run = await StartRunAsync(store);
        var budget = RunBudget(run);
        var segment = Guid.NewGuid();
        await using var connection = await SqlServerTestDatabase.OpenAsync();
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync();
        Assert.Equal(WorkflowEnqueueResult.Ok, await store.ContinueRunAsync(Continuation(run, run.RunId, segment), T0, transaction));

        var set = Task.Run(async () => await store.SetBudgetAsync(budget, null, T0));
        await SqlServerLockWaits.UntilBlockedByAsync(connection, set);
        await transaction.CommitAsync();

        Assert.Equal(BudgetSetResult.Created, await set.WaitAsync(NoWait));
        Assert.Equal(segment, Assert.Single(await store.GetBudgetsAsync([budget.BudgetKey])).WorkflowId);
    }

    // A post that names the old segment takes the run's inbox row before it reads the run's current segment, so it
    // waits for an open continuation and then lands in the new segment.
    [Fact]
    public async Task APostToTheOldSegment_WaitsForAnOpenContinuation_AndLandsInTheNewSegment()
    {
        var store = await SqlServerTestDatabase.CreateFreshStoreAsync();
        var run = await StartRunAsync(store);
        var segment = Guid.NewGuid();
        await using var connection = await SqlServerTestDatabase.OpenAsync();
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync();
        Assert.Equal(WorkflowEnqueueResult.Ok, await store.ContinueRunAsync(Continuation(run, run.RunId, segment), T0, transaction));

        var signal = Signal(run.RunId, "late");
        var post = Task.Run(async () => await store.PostSignalAsync(signal, T0));
        await SqlServerLockWaits.UntilBlockedByAsync(connection, post);
        await transaction.CommitAsync();

        Assert.Equal(SignalPostResult.Posted, await post.WaitAsync(NoWait));
        Assert.Equal(signal.SignalId, Assert.Single(await store.ListSignalsAsync(segment)).SignalId);
        Assert.Empty(await store.ListSignalsAsync(run.RunId));
    }

    // The continuation reads the old segment's cancel marker under a shared lock, so it waits for an open cancel mark
    // and is then refused, and the cancelled run gets no new segment with work to run. The mark is the store's own
    // statement, held open in a transaction.
    [Fact]
    public async Task AContinuation_WaitsForAnOpenCancelMarkOfItsSegment_AndIsRefused_SoNoNewSegmentRuns()
    {
        var store = await SqlServerTestDatabase.CreateFreshStoreAsync();
        var run = await StartRunAsync(store);
        await using var connection = await SqlServerTestDatabase.OpenAsync();
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync();
        await using (var mark = new SqlCommand(
            "UPDATE backwave.workflows SET cancelled_at = COALESCE(cancelled_at, @now) WHERE workflow_id = @id", connection, transaction))
        {
            mark.Parameters.AddWithValue("now", T0);
            mark.Parameters.AddWithValue("id", run.RunId);
            Assert.Equal(1, await mark.ExecuteNonQueryAsync());
        }

        var segment = Guid.NewGuid();
        var continuation = Task.Run(async () => await store.ContinueRunAsync(Continuation(run, run.RunId, segment), T0));
        await SqlServerLockWaits.UntilBlockedByAsync(connection, continuation);
        await transaction.CommitAsync();

        Assert.Equal(WorkflowEnqueueResult.WorkflowCancelled, await continuation.WaitAsync(NoWait));
        Assert.Null(await store.GetWorkflowAsync(segment));
        Assert.Empty(await store.ClaimAsync(new ClaimRequest("w1", [run.Queue], 1, TimeSpan.FromMinutes(5), T0)));
    }

    // A continuation moves its run's budget rows by a seek in the workflow index, so it locks no other budget row and
    // does not wait for an open reserve on another budget.
    [Fact]
    public async Task AContinuation_DoesNotWaitForAnOpenReserveOnAnotherBudget()
    {
        var store = await SqlServerTestDatabase.CreateFreshStoreAsync();
        var run = await StartRunAsync(store);
        var budget = RunBudget(run);
        Assert.Equal(BudgetSetResult.Created, await store.SetBudgetAsync(budget, null, T0));
        var slot = await SqlServerBudgetTests.LeaseSlotAsync(store);
        await using var connection = await SqlServerTestDatabase.OpenAsync();
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync();
        Assert.IsType<BudgetReserveResult.Reserved>(await store.ReserveAsync(
            SqlServerBudgetTests.Reservation(slot, 10, SqlServerBudgetTests.Hard("unrelated", limit: 100)), T0, transaction));

        var segment = Guid.NewGuid();
        Assert.Equal(WorkflowEnqueueResult.Ok, await SqlServerLockWaits.WithoutWaitingOnAsync(
            connection, store.ContinueRunAsync(Continuation(run, run.RunId, segment), T0).AsTask()));
        await transaction.CommitAsync();
        Assert.Equal(segment, Assert.Single(await store.GetBudgetsAsync([budget.BudgetKey])).WorkflowId);
    }

    [Fact]
    public async Task TheSweep_SkipsADrainedSegmentOfARunUnderAnOpenPost_WithoutWaiting_AndLeavesNoInboxRowAfterTheLastSegment()
    {
        var store = await SqlServerTestDatabase.CreateFreshStoreAsync();
        var run = await StartRunAsync(store);
        var (second, rollOver) = await ContinueAsync(store, run, run.RunId);
        var (third, root) = await ContinueAsync(store, run, second);
        await SucceedAsync(store, rollOver);
        await using var connection = await SqlServerTestDatabase.OpenAsync();
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync();
        Assert.Equal(SignalPostResult.Posted, await store.PostSignalAsync(Signal(run.RunId, "open"), T0, transaction));

        Assert.Equal(1, await store.PurgeTerminalAsync(TerminalStateClass.SucceededOrCancelled, T0, 10).AsTask().WaitAsync(NoWait));
        Assert.NotNull(await store.GetWorkflowAsync(second));
        await transaction.CommitAsync();
        Assert.Equal(0, await store.PurgeTerminalAsync(TerminalStateClass.SucceededOrCancelled, T0, 10));
        Assert.Null(await store.GetWorkflowAsync(second));
        Assert.Single(await store.ListSignalsAsync(third));

        await SucceedAsync(store, run.Slot);
        await SucceedAsync(store, root);
        Assert.Equal(2, await store.PurgeTerminalAsync(TerminalStateClass.SucceededOrCancelled, T0, 10));
        Assert.Null(await store.GetWorkflowAsync(run.RunId));
        Assert.Null(await store.GetWorkflowAsync(third));
        Assert.Equal(0, await SqlServerTestDatabase.InboxRowsAsync(run.RunId));
    }

    // SQL Server ignores trailing spaces when it compares strings, so "$run " would match the run key.
    [Fact]
    public async Task AContinuationFromAWorkflowWhoseAttributeKeyIsTheRunKeyWithATrailingSpace_IsRefusedAsNotOfTheRun()
    {
        var store = await SqlServerTestDatabase.CreateFreshStoreAsync();
        var run = await StartRunAsync(store);
        var other = Guid.NewGuid();
        Assert.Equal(WorkflowEnqueueResult.Ok, await store.StartRunAsync(
            new WorkflowDefinition { WorkflowId = other, Members = [Member(run.Queue)] },
            T0, Address(1), "state"u8.ToArray(), [new RunAttribute(RunAttribute.RunKey + " ", run.RunId.ToString("D"))]));

        await Assert.ThrowsAsync<ArgumentException>(async () => await store.ContinueRunAsync(Continuation(run, other, Guid.NewGuid()), T0));
    }

    private sealed record Run(Guid RunId, string Queue, JobRecord Slot);

    private static async Task<Run> StartRunAsync(SqlServerJobStore store)
    {
        var runId = Guid.NewGuid();
        var queue = $"continue-{runId:N}";
        Assert.Equal(WorkflowEnqueueResult.Ok, await store.StartRunAsync(
            new WorkflowDefinition { WorkflowId = runId, Members = [Member(queue)] },
            T0, Address(1), "state"u8.ToArray(), [new RunAttribute(RunAttribute.RunKey, runId.ToString("D"))]));
        return new Run(runId, queue, await ClaimAsync(store, queue));
    }

    private static async Task<(Guid Segment, JobRecord Root)> ContinueAsync(SqlServerJobStore store, Run run, Guid from)
    {
        var segment = Guid.NewGuid();
        Assert.Equal(WorkflowEnqueueResult.Ok, await store.ContinueRunAsync(Continuation(run, from, segment), T0));
        return (segment, await ClaimAsync(store, run.Queue));
    }

    private static RunContinuation Continuation(Run run, Guid from, Guid segment) => new()
    {
        RunId = run.RunId,
        From = from,
        Segment = new WorkflowDefinition { WorkflowId = segment, Members = [Member(run.Queue)] },
        Attributes = [],
        States = [Address(1)],
        OutputAddress = Address(2),
        Output = "output"u8.ToArray(),
    };

    private static NewBudget RunBudget(Run run)
        => new() { BudgetKey = $"run-{run.RunId:N}/tokens", Mode = BudgetMode.Hard, Unit = "tokens", Limit = 10, WorkflowId = run.RunId };

    private static async Task<JobRecord> ClaimAsync(SqlServerJobStore store, string queue)
        => Assert.Single(await store.ClaimAsync(new ClaimRequest("w1", [queue], 1, TimeSpan.FromMinutes(5), T0)));

    private static async Task SucceedAsync(SqlServerJobStore store, JobRecord leased)
        => Assert.Equal(OutcomeResult.Applied, await store.ReportOutcomeAsync(leased.JobId, "w1", leased.Attempt, new JobOutcome.Success(), T0));

    private static NewJob Member(string queue) => new(Guid.NewGuid(), "continue-probe", "{}"u8.ToArray(), queue, T0);

    private static byte[] Address(byte seed) => Enumerable.Repeat(seed, StateBlobAddress.Length).ToArray();

    private static SignalPost Signal(Guid runId, string dedupeKey) => new()
    {
        RunId = runId,
        WorkflowId = runId,
        SignalId = Guid.NewGuid(),
        WaitKey = WaitKey,
        DedupeKey = dedupeKey,
        Payload = "yes"u8.ToArray(),
    };

    private static WaitRequest Wait(Guid workflowId, Guid slotId) => new()
    {
        WorkflowId = workflowId,
        SlotId = slotId,
        WaitKey = WaitKey,
        Successor = new NewJob(Guid.NewGuid(), "continue-probe", "{}"u8.ToArray(), "continue-held", T0.AddDays(1)) { Parents = [slotId] },
    };
}
