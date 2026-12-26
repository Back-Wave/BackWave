using System.Data;
using BackWave.Storage;
using Microsoft.Data.SqlClient;

namespace BackWave.SqlServer.Tests;

[Collection("sqlserver")]
public sealed class SqlServerPooledIsolationTests : IDisposable
{
    private const int MoreConnectionsThanAStoreCallHolds = 8;

    // sys.dm_exec_sessions.transaction_isolation_level.
    private const short Serializable = 4;

    private static readonly DateTimeOffset T0 = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task ADirtyRunSummaryClaim_ClaimsTheDirtyRun_OnAPooledConnectionAnAppLeftSerializable()
    {
        var store = await SqlServerTestDatabase.CreateFreshStoreAsync();
        var runId = Guid.NewGuid();
        await StartRunAsync(store, runId, new RunSummaryValues
        {
            RunId = runId, Segment = runId, Agent = "triage", Version = 1, Status = 0, StartedAt = T0,
        });
        await LeaveSerializableConnectionsInThePoolAsync();

        var claimed = await store.ClaimDirtyRunSummariesAsync(
            new() { RefreshedBefore = DateTimeOffset.MaxValue, StaleBefore = T0 }, T0.AddSeconds(1));

        Assert.Equal([new DirtyRunSummary(runId, "triage", 1, WalkFrom: null)], claimed);
    }

    [Fact]
    public async Task APumpStatusWrite_StoresTheStatusAndReapsAStaleOne_OnAPooledConnectionAnAppLeftSerializable()
    {
        var store = await SqlServerTestDatabase.CreateFreshStoreAsync();
        await store.WritePumpStatusesAsync([Pump("stale", T0)], reapBefore: T0, maxReap: 10);
        await LeaveSerializableConnectionsInThePoolAsync();

        var fresh = Pump("fresh", T0.AddHours(1));
        await store.WritePumpStatusesAsync([fresh], reapBefore: T0.AddMinutes(1), maxReap: 10);

        Assert.Equal([fresh], await store.ListPumpStatusesAsync());
    }

    [Fact]
    public async Task ATerminalPurge_DeletesTheSucceededJob_OnAPooledConnectionAnAppLeftSerializable()
    {
        var store = await SqlServerTestDatabase.CreateFreshStoreAsync();
        var job = Job($"pooled-{Guid.NewGuid():N}");
        Assert.Equal(EnqueueResult.Ok, await store.EnqueueAsync(job, T0));
        var leased = Assert.Single(await store.ClaimAsync(new ClaimRequest("w1", [job.Queue], 1, TimeSpan.FromMinutes(5), T0)));
        Assert.Equal(OutcomeResult.Applied, await store.ReportOutcomeAsync(job.JobId, "w1", leased.Attempt, new JobOutcome.Success(), T0));
        await LeaveSerializableConnectionsInThePoolAsync();

        Assert.Equal(1, await store.PurgeTerminalAsync(TerminalStateClass.SucceededOrCancelled, T0.AddDays(1), 10));

        Assert.Null(await store.GetJobAsync(job.JobId));
    }

    [Fact]
    public async Task AJobRead_ReturnsTheCommittedJobWithoutWaitingOnAnotherSessionsUpdate_OnAPooledConnectionAnAppLeftSerializable()
    {
        var store = await SqlServerTestDatabase.CreateFreshStoreAsync();
        var job = Job($"pooled-{Guid.NewGuid():N}");
        Assert.Equal(EnqueueResult.Ok, await store.EnqueueAsync(job, T0));
        await LeaveSerializableConnectionsInThePoolAsync();

        await using var holder = await SqlServerTestDatabase.OpenAsync();
        await using var transaction = (SqlTransaction)await holder.BeginTransactionAsync(IsolationLevel.ReadCommitted);
        await HoldJobRowAsync(holder, transaction, job.JobId);

        var read = await SqlServerLockWaits.WithoutWaitingOnAsync(holder, store.GetJobAsync(job.JobId).AsTask());

        Assert.Equal((job.JobId, 0), (read!.JobId, read.Attempt));
    }

    public void Dispose() => ClearThePool();

    private static async Task LeaveSerializableConnectionsInThePoolAsync()
    {
        ClearThePool();

        var connections = new List<SqlConnection>();
        try
        {
            for (var i = 0; i < MoreConnectionsThanAStoreCallHolds; i++)
            {
                connections.Add(await SqlServerTestDatabase.OpenAsync());
            }
            foreach (var connection in connections)
            {
                await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(IsolationLevel.Serializable);
                await using var read = new SqlCommand("SELECT count(*) FROM backwave.jobs", connection, transaction);
                await read.ExecuteScalarAsync();
                await transaction.CommitAsync();
            }
        }
        finally
        {
            foreach (var connection in connections)
            {
                await connection.DisposeAsync();
            }
        }

        await AssertThePoolKeptSerializableAsync();
    }

    private static async Task AssertThePoolKeptSerializableAsync()
    {
        await using var reopened = await SqlServerTestDatabase.OpenAsync();
        await using var level = new SqlCommand(
            "SELECT transaction_isolation_level FROM sys.dm_exec_sessions WHERE session_id = @@SPID", reopened);
        Assert.True(
            (short)(await level.ExecuteScalarAsync())! == Serializable,
            "Precondition: a pooled connection kept the SERIALIZABLE level of the app's last transaction.");
    }

    private static void ClearThePool()
    {
        using var any = new SqlConnection(SqlServerTestDatabase.ConnectionString);
        SqlConnection.ClearPool(any);
    }

    private static async Task HoldJobRowAsync(SqlConnection holder, SqlTransaction transaction, Guid jobId)
    {
        await using var hold = new SqlCommand("UPDATE backwave.jobs SET attempt = attempt + 1 WHERE job_id = @jobId", holder, transaction);
        hold.Parameters.AddWithValue("jobId", jobId);
        Assert.Equal(1, await hold.ExecuteNonQueryAsync());
    }

    private static async Task StartRunAsync(SqlServerJobStore store, Guid runId, RunSummaryValues summary)
        => Assert.Equal(WorkflowEnqueueResult.Ok, await store.StartRunAsync(
            new WorkflowDefinition { WorkflowId = runId, Members = [Job($"pooled-{runId:N}")] },
            T0, new byte[StateBlobAddress.Length], "s"u8.ToArray(), [new RunAttribute(RunAttribute.RunKey, runId.ToString("D"))],
            summary: summary));

    private static PumpStatus Pump(string workerId, DateTimeOffset reportedAt) => new()
    {
        WorkerId = workerId, WorkerGroup = "pooled-isolation", State = PumpState.Running, ReportedAt = reportedAt,
        ReportInterval = TimeSpan.FromSeconds(30),
    };

    private static NewJob Job(string queue) => new(Guid.NewGuid(), "pooled-isolation", "{}"u8.ToArray(), queue, T0);
}
