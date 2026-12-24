using BackWave.Storage;
using Oracle.ManagedDataAccess.Client;

namespace BackWave.Oracle.Tests;

/// <summary>
/// The part of the Oracle run summary store that the Conformance Suite cannot see: Oracle stores '' as NULL, so a
/// summary's empty principal, subject, and failure reason must still read back empty, and a null one null. A claim
/// skips a row that another transaction holds instead of waiting for it, and a reconcile does not cut a workflow name
/// down to the agent column.
/// </summary>
[Collection("oracle")]
public sealed class OracleRunSummaryTests
{
    private static readonly DateTimeOffset T0 = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    private static readonly TimeSpan NoWait = TimeSpan.FromSeconds(10);

    [Fact]
    public async Task AnEmptyText_ReadsBackEmpty_AndANullOneNull()
    {
        var store = await OracleTestDatabase.CreateFreshStoreAsync();
        var (empty, absent) = (Guid.NewGuid(), Guid.NewGuid());
        var emptyTexts = await StartAsync(store, empty, text: "");
        var noTexts = await StartAsync(store, absent, text: null);

        var rows = await store.ListRunSummariesAsync(new());
        Assert.Equal(emptyTexts, Assert.Single(rows, row => row.Summary.RunId == empty).Summary);
        Assert.Equal(noTexts, Assert.Single(rows, row => row.Summary.RunId == absent).Summary);

        var rewritten = emptyTexts with { Principal = null, Subject = "", FailureReason = null };
        Assert.True(Assert.Single(await store.WriteRunSummariesAsync([new RunSummaryWrite(rewritten, 1, null, WalkFrom: null)], T0.AddMinutes(1))));
        Assert.Equal(rewritten, Assert.Single(await store.ListRunSummariesAsync(new()), row => row.Summary.RunId == empty).Summary);
    }

    [Fact]
    public async Task AClaim_SkipsARowThatAnotherTransactionHolds_WithoutWaiting_AndALaterClaimTakesIt()
    {
        var store = await OracleTestDatabase.CreateFreshStoreAsync();
        var (held, free) = (Guid.NewGuid(), Guid.NewGuid());
        await StartAsync(store, held, text: null);
        await StartAsync(store, free, text: null);

        await using (var holder = await OracleTestDatabase.OpenAsync())
        await using (var transaction = (OracleTransaction)await holder.BeginTransactionAsync())
        {
            await using var hold = new OracleCommand(
                "UPDATE backwave.agent_runs SET dirty_version = dirty_version + 1 WHERE run_id = :runId", holder)
            {
                BindByName = true,
                Transaction = transaction,
            };
            hold.Parameters.Add(new OracleParameter("runId", OracleDbType.Raw) { Value = held.ToByteArray() });
            Assert.Equal(1, await hold.ExecuteNonQueryAsync());

            Assert.Equal(
                [new DirtyRunSummary(free, "triage", 1, WalkFrom: null)], await ClaimAsync(store, DateTimeOffset.MaxValue, T0.AddSeconds(1)).WaitAsync(NoWait));
            await transaction.RollbackAsync();
        }

        Assert.Equal([new DirtyRunSummary(held, "triage", 1, WalkFrom: null)], await ClaimAsync(store, T0.AddSeconds(1), T0.AddSeconds(2)));
    }

    [Fact]
    public async Task AReconcile_LeavesOutAWorkflowNameLongerThanTheAgentColumn_AndAddsTheOtherRuns()
    {
        var store = await OracleTestDatabase.CreateFreshStoreAsync();
        var (named, longNamed) = (Guid.NewGuid(), Guid.NewGuid());
        await StartWithoutASummaryAsync(store, named, "triage");
        await StartWithoutASummaryAsync(store, longNamed, new string('n', 1001));

        Assert.Equal(new RunSummaryReconcileResult(0, 1, 0), await store.ReconcileRunSummariesAsync(10, DateTimeOffset.UtcNow));
        var row = Assert.Single(await store.ListRunSummariesAsync(new()));
        Assert.Equal((named, "triage"), (row.Summary.RunId, row.Summary.Agent));
    }

    private static Task<IReadOnlyList<DirtyRunSummary>> ClaimAsync(OracleJobStore store, DateTimeOffset refreshedBefore, DateTimeOffset now)
        => store.ClaimDirtyRunSummariesAsync(new() { RefreshedBefore = refreshedBefore, StaleBefore = T0 }, now).AsTask();

    private static async Task<RunSummaryValues> StartAsync(OracleJobStore store, Guid runId, string? text)
    {
        var summary = new RunSummaryValues
        {
            RunId = runId,
            Segment = runId,
            Agent = "triage",
            Version = 1,
            Status = 0,
            StartedAt = T0,
            Principal = text,
            Subject = text,
            FailureReason = text,
        };
        Assert.Equal(WorkflowEnqueueResult.Ok, await store.StartRunAsync(
            new WorkflowDefinition { WorkflowId = runId, Members = [new NewJob(Guid.NewGuid(), "run-summary", "{}"u8.ToArray(), "default", T0)] },
            T0, new byte[StateBlobAddress.Length], "s"u8.ToArray(), [new RunAttribute(RunAttribute.RunKey, runId.ToString("D"))],
            summary: summary));
        return summary;
    }

    private static async Task StartWithoutASummaryAsync(OracleJobStore store, Guid runId, string name)
        => Assert.Equal(WorkflowEnqueueResult.Ok, await store.StartRunAsync(
            new WorkflowDefinition
            {
                WorkflowId = runId, Name = name, Members = [new NewJob(Guid.NewGuid(), "run-summary", "{}"u8.ToArray(), "default", T0)],
            },
            T0, new byte[StateBlobAddress.Length], "s"u8.ToArray(), [new RunAttribute(RunAttribute.RunKey, runId.ToString("D"))]));
}
