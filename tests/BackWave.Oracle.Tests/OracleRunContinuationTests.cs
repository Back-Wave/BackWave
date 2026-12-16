using BackWave.Storage;
using Oracle.ManagedDataAccess.Client;

namespace BackWave.Oracle.Tests;

/// <summary>
/// The Oracle run continuation beyond the Conformance clauses: every op of a run waits on one lock in every segment
/// of the run, its inbox row. So a decision in a later segment waits for an open post to the run, a continuation
/// waits for an open post or run-scoped budget set and moves its signal or budget, a run-scoped budget set that
/// names the old segment waits for an open continuation and lands on the new one, and the retention sweep skips a
/// segment of a run under an open post without waiting. Each test uses its own queue.
/// </summary>
[Collection("oracle")]
public sealed class OracleRunContinuationTests
{
    private const string WaitKey = "approve";
    private static readonly DateTimeOffset T0 = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
    private static readonly TimeSpan NoWait = TimeSpan.FromSeconds(10);

    [Fact]
    public async Task ADecisionInALaterSegment_WaitsForAnOpenPostToTheRun_AndClaimsItsSignal()
    {
        var store = await OracleTestDatabase.CreateFreshStoreAsync();
        var run = await StartRunAsync(store);
        var (segment, root) = await ContinueAsync(store, run, run.RunId);
        await using var connection = await OpenAsync();
        await using var transaction = (OracleTransaction)await connection.BeginTransactionAsync();
        var signal = Signal(run.RunId, "open");
        Assert.Equal(SignalPostResult.Posted, await store.PostSignalAsync(signal, T0, transaction));

        var decision = Task.Run(async () => await store.DecideAsync(Wait(segment, root.JobId), T0));
        await OracleLockWaits.UntilBlockedByAsync(connection, decision);
        await transaction.CommitAsync();

        Assert.Equal(signal.SignalId, Assert.IsType<WaitDecision.Claimed>(await decision.WaitAsync(NoWait)).Signal.SignalId);
    }

    [Fact]
    public async Task AContinuation_WaitsForAnOpenRunBudgetSet_AndMovesTheBudget()
    {
        var store = await OracleTestDatabase.CreateFreshStoreAsync();
        var run = await StartRunAsync(store);
        var budget = RunBudget(run);
        await using var connection = await OpenAsync();
        await using var transaction = (OracleTransaction)await connection.BeginTransactionAsync();
        Assert.Equal(BudgetSetResult.Created, await store.SetBudgetAsync(budget, null, T0, transaction));

        var segment = Guid.NewGuid();
        var continuation = Task.Run(async () => await store.ContinueRunAsync(Continuation(run, run.RunId, segment), T0));
        await OracleLockWaits.UntilBlockedByAsync(connection, continuation);
        await transaction.CommitAsync();

        Assert.Equal(WorkflowEnqueueResult.Ok, await continuation.WaitAsync(NoWait));
        Assert.Equal(segment, Assert.Single(await store.GetBudgetsAsync([budget.BudgetKey])).WorkflowId);
    }

    [Fact]
    public async Task AContinuation_WaitsForAnOpenPostToTheRun_AndMovesItsSignal()
    {
        var store = await OracleTestDatabase.CreateFreshStoreAsync();
        var run = await StartRunAsync(store);
        await using var connection = await OpenAsync();
        await using var transaction = (OracleTransaction)await connection.BeginTransactionAsync();
        var signal = Signal(run.RunId, "open");
        Assert.Equal(SignalPostResult.Posted, await store.PostSignalAsync(signal, T0, transaction));

        var segment = Guid.NewGuid();
        var continuation = Task.Run(async () => await store.ContinueRunAsync(Continuation(run, run.RunId, segment), T0));
        await OracleLockWaits.UntilBlockedByAsync(connection, continuation);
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
        var store = await OracleTestDatabase.CreateFreshStoreAsync();
        var run = await StartRunAsync(store);
        var budget = RunBudget(run);
        var segment = Guid.NewGuid();
        await using var connection = await OpenAsync();
        await using var transaction = (OracleTransaction)await connection.BeginTransactionAsync();
        Assert.Equal(WorkflowEnqueueResult.Ok, await store.ContinueRunAsync(Continuation(run, run.RunId, segment), T0, transaction));

        var set = Task.Run(async () => await store.SetBudgetAsync(budget, null, T0));
        await OracleLockWaits.UntilBlockedByAsync(connection, set);
        await transaction.CommitAsync();

        Assert.Equal(BudgetSetResult.Created, await set.WaitAsync(NoWait));
        Assert.Equal(segment, Assert.Single(await store.GetBudgetsAsync([budget.BudgetKey])).WorkflowId);
    }

    [Fact]
    public async Task TheSweep_SkipsADrainedSegmentOfARunUnderAnOpenPost_WithoutWaiting_AndLeavesNoInboxRowAfterTheLastSegment()
    {
        var store = await OracleTestDatabase.CreateFreshStoreAsync();
        var run = await StartRunAsync(store);
        var (second, rollOver) = await ContinueAsync(store, run, run.RunId);
        var (third, root) = await ContinueAsync(store, run, second);
        await SucceedAsync(store, rollOver);
        await using var connection = await OpenAsync();
        await using var transaction = (OracleTransaction)await connection.BeginTransactionAsync();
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
        Assert.Equal(0, await InboxRowsAsync(run.RunId));
    }

    private sealed record Run(Guid RunId, string Queue, JobRecord Slot);

    // A run with its $run row and one state, whose one member is leased.
    private static async Task<Run> StartRunAsync(OracleJobStore store)
    {
        var runId = Guid.NewGuid();
        var queue = $"continue-{runId:N}";
        Assert.Equal(WorkflowEnqueueResult.Ok, await store.StartRunAsync(
            new WorkflowDefinition { WorkflowId = runId, Members = [Member(queue)] },
            T0, Address(1), "state"u8.ToArray(), [new RunAttribute(RunAttribute.RunKey, runId.ToString("D"))]));
        return new Run(runId, queue, await ClaimAsync(store, queue));
    }

    // Continues the run from segment from into a new segment, and leases the new segment's root.
    private static async Task<(Guid Segment, JobRecord Root)> ContinueAsync(OracleJobStore store, Run run, Guid from)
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

    private static async Task<JobRecord> ClaimAsync(OracleJobStore store, string queue)
        => Assert.Single(await store.ClaimAsync(new ClaimRequest("w1", [queue], 1, TimeSpan.FromMinutes(5), T0)));

    private static async Task SucceedAsync(OracleJobStore store, JobRecord leased)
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

    private static async Task<OracleConnection> OpenAsync()
    {
        var connection = new OracleConnection(OracleTestDatabase.ConnectionString);
        await connection.OpenAsync();
        return connection;
    }

    private static async Task<int> InboxRowsAsync(Guid runId)
    {
        await using var connection = await OpenAsync();
        await using var count = new OracleCommand("SELECT COUNT(*) FROM backwave.agent_inboxes WHERE run_id = :runId", connection);
        count.Parameters.Add(new OracleParameter("runId", OracleDbType.Raw) { Size = 16, Value = runId.ToByteArray() });
        return Convert.ToInt32(await count.ExecuteScalarAsync());
    }
}
