using BackWave.Storage;
using Npgsql;

namespace BackWave.Postgres.Tests;

/// <summary>
/// The Postgres signal inbox beyond the Conformance clauses: a post that wakes a waiting successor sends its
/// queue a wake-up hint with the commit, an open post never makes an append or the cancel mark wait, and the
/// retention sweep never waits on an open post and leaves no inbox row behind. Each test uses its own queue,
/// so a hint from anything else on the channel cannot pass for its own.
/// </summary>
[Collection("postgres")]
public sealed class PostgresSignalInboxTests
{
    private const string WaitKey = "approve";
    private static readonly DateTimeOffset T0 = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
    private static readonly TimeSpan NoWait = TimeSpan.FromSeconds(10);

    [Fact]
    public async Task APostThatWakesAWaitingSuccessor_SendsItsQueueOneHint_OnItsOwnCommit()
    {
        await using var store = await PostgresTestDatabase.CreateFreshStoreAsync();
        var (workflowId, queue) = await WaitingSuccessorAsync(store);
        await using var listener = await HintListener.StartAsync();

        Assert.Equal(SignalPostResult.Posted, await store.PostSignalAsync(Signal(workflowId, "go"), T0.AddMinutes(1)));

        Assert.Equal([queue], For(await listener.DrainAsync(), queue));
    }

    [Fact]
    public async Task APostInACallerTransaction_SendsTheHintWithTheCallersCommit()
    {
        await using var store = await PostgresTestDatabase.CreateFreshStoreAsync();
        var (workflowId, queue) = await WaitingSuccessorAsync(store);
        await using var listener = await HintListener.StartAsync();
        await using var connection = await OpenAsync();
        await using var transaction = await connection.BeginTransactionAsync();

        Assert.Equal(SignalPostResult.Posted, await store.PostSignalAsync(Signal(workflowId, "go"), T0.AddMinutes(1), transaction));
        Assert.Empty(For(await listener.DrainAsync(), queue));
        await transaction.CommitAsync();

        Assert.Equal([queue], For(await listener.DrainAsync(), queue));
    }

    [Fact]
    public async Task AnOpenPost_NeverMakesAnAppendOrTheCancelMarkWait()
    {
        await using var store = await PostgresTestDatabase.CreateFreshStoreAsync();
        var (workflowId, _) = await LeaseSlotAsync(store);
        await using var connection = await OpenAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        Assert.Equal(SignalPostResult.Posted, await store.PostSignalAsync(Signal(workflowId, "open"), T0, transaction));

        var member = Member($"inbox-{Guid.NewGuid():N}", T0);
        Assert.Equal(WorkflowEnqueueResult.Ok, await store.EnqueueWorkflowAsync(
            new WorkflowDefinition { WorkflowId = workflowId, Members = [member], IsAppend = true }, T0).AsTask().WaitAsync(NoWait));
        Assert.True(await store.MarkWorkflowCancelledAsync(workflowId, T0).AsTask().WaitAsync(NoWait));
        await transaction.CommitAsync();

        Assert.Single(await store.ListSignalsAsync(workflowId));
        Assert.NotNull(await store.GetJobAsync(member.JobId));
    }

    [Fact]
    public async Task TheSweep_SkipsARunUnderAnOpenPostWithoutWaiting_AndClearsItAndItsInboxRowAfterTheCommit()
    {
        await using var store = await PostgresTestDatabase.CreateFreshStoreAsync();
        var (workflowId, slot) = await LeaseSlotAsync(store);
        Assert.Equal(SignalPostResult.Posted, await store.PostSignalAsync(Signal(workflowId, "committed"), T0));
        await using var connection = await OpenAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        Assert.Equal(SignalPostResult.Posted, await store.PostSignalAsync(Signal(workflowId, "open"), T0, transaction));
        Assert.Equal(OutcomeResult.Applied, await store.ReportOutcomeAsync(slot.JobId, "w1", slot.Attempt, new JobOutcome.Success(), T0));

        Assert.Equal(1, await store.PurgeTerminalAsync(TerminalStateClass.SucceededOrCancelled, T0, 10).AsTask().WaitAsync(NoWait));
        Assert.Single(await store.ListSignalsAsync(workflowId));
        await transaction.CommitAsync();
        Assert.Equal(2, (await store.ListSignalsAsync(workflowId)).Count);

        Assert.Equal(0, await store.PurgeTerminalAsync(TerminalStateClass.SucceededOrCancelled, T0, 10));
        Assert.Empty(await store.ListSignalsAsync(workflowId));
        Assert.Equal(0, await InboxRowsAsync(workflowId));
    }

    [Fact]
    public async Task AnInboxRowWithNoWorkflow_IsDeletedByTheNextSweep()
    {
        await using var store = await PostgresTestDatabase.CreateFreshStoreAsync();
        var unknown = Guid.NewGuid();
        await using (var connection = await OpenAsync())
        {
            await using var transaction = await connection.BeginTransactionAsync();
            Assert.Equal(SignalPostResult.RunEnded, await store.PostSignalAsync(Signal(unknown, "late"), T0, transaction));
            await transaction.CommitAsync();
        }
        Assert.Equal(1, await InboxRowsAsync(unknown));

        await store.PurgeTerminalAsync(TerminalStateClass.SucceededOrCancelled, T0, 10);

        Assert.Equal(0, await InboxRowsAsync(unknown));
    }

    // A run whose slot held on the wait key and then succeeded, so its successor is Scheduled a day out on a
    // queue of its own.
    private static async Task<(Guid WorkflowId, string Queue)> WaitingSuccessorAsync(PostgresJobStore store)
    {
        var (workflowId, slot) = await LeaseSlotAsync(store);
        var queue = $"inbox-{Guid.NewGuid():N}";
        var request = new WaitRequest
        {
            WorkflowId = workflowId,
            SlotId = slot.JobId,
            WaitKey = WaitKey,
            Successor = Member(queue, T0.AddDays(1)) with { Parents = [slot.JobId] },
        };
        Assert.IsType<WaitDecision.Held>(await store.DecideAsync(request, T0));
        Assert.Equal(OutcomeResult.Applied, await store.ReportOutcomeAsync(slot.JobId, "w1", slot.Attempt, new JobOutcome.Success(), T0));
        Assert.Equal(JobState.Scheduled, (await store.GetJobAsync(request.Successor.JobId))!.State);
        return (workflowId, queue);
    }

    private static async Task<(Guid WorkflowId, JobRecord Slot)> LeaseSlotAsync(PostgresJobStore store)
    {
        var workflowId = Guid.NewGuid();
        var queue = $"inbox-{Guid.NewGuid():N}";
        Assert.Equal(WorkflowEnqueueResult.Ok, await store.EnqueueWorkflowAsync(
            new WorkflowDefinition { WorkflowId = workflowId, Members = [Member(queue, T0)] }, T0));
        var slot = Assert.Single(await store.ClaimAsync(new ClaimRequest("w1", [queue], 1, TimeSpan.FromMinutes(5), T0)));
        return (workflowId, slot);
    }

    private static NewJob Member(string queue, DateTimeOffset dueTime)
        => new(Guid.NewGuid(), "inbox-probe", "{}"u8.ToArray(), queue, dueTime);

    private static SignalPost Signal(Guid workflowId, string dedupeKey) => new()
    {
        RunId = workflowId,
        WorkflowId = workflowId,
        SignalId = Guid.NewGuid(),
        WaitKey = WaitKey,
        DedupeKey = dedupeKey,
        Payload = "yes"u8.ToArray(),
    };

    private static IReadOnlyList<string> For(IReadOnlyList<string> hints, string queue)
        => hints.Where(hint => hint == queue).ToArray();

    private static async Task<NpgsqlConnection> OpenAsync()
    {
        var connection = new NpgsqlConnection(PostgresTestDatabase.ConnectionString);
        await connection.OpenAsync();
        return connection;
    }

    private static async Task<long> InboxRowsAsync(Guid runId)
    {
        await using var connection = await OpenAsync();
        await using var count = new NpgsqlCommand("SELECT count(*) FROM backwave.agent_inboxes WHERE run_id = @runId", connection);
        count.Parameters.AddWithValue("runId", runId);
        return (long)(await count.ExecuteScalarAsync())!;
    }
}
