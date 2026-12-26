using System.Data.Common;
using BackWave.Conformance;
using BackWave.Storage;
using Oracle.ManagedDataAccess.Client;
using Xunit.Abstractions;

namespace BackWave.Oracle.Tests;

/// <summary>The Conformance Suite against real Oracle (spec §10).</summary>
[Collection("oracle")]
public sealed class OracleConformanceTests(ITestOutputHelper output) : ConformanceSuite(output), IAsyncLifetime
{
    private readonly List<OracleConnection> _callerConnections = [];

    // Every optional capability: the store computes NextDue, hands leases back, names its observer
    // refusals, and applies a batch inside one Oracle transaction (a per-row fenced UPDATE loop, committed
    // once); the hooks below provide the rest.
    protected override ConformanceCapabilities Capabilities
        => ConformanceCapabilities.NextDue
        | ConformanceCapabilities.LeaseRelinquish
        | ConformanceCapabilities.ObserverReportOutcomes
        | ConformanceCapabilities.AtomicBatchOutcomes
        | ConformanceCapabilities.FaultInjection
        | ConformanceCapabilities.ForcedInterleaving
        | ConformanceCapabilities.QueueConfigLock
        | ConformanceCapabilities.ConcurrentTagInsert
        | ConformanceCapabilities.ConcurrentEdgeInsert
        | ConformanceCapabilities.OutOfBandStateWrite
        | ConformanceCapabilities.PumpStatuses
        | ConformanceCapabilities.PurgeWalks
        | ConformanceCapabilities.StateBlobs
        | ConformanceCapabilities.RunIndex
        | ConformanceCapabilities.SignalInbox
        | ConformanceCapabilities.GovernanceAudit
        | ConformanceCapabilities.AgentControls
        | ConformanceCapabilities.Budgets
        | ConformanceCapabilities.RunContinuation
        | ConformanceCapabilities.JobHistoryBatch
        | ConformanceCapabilities.JobOutputBatch
        | ConformanceCapabilities.RunSummary;

    protected override async ValueTask<IJobStore> CreateStoreAsync(JobHistoryPolicy historyPolicy)
        => await OracleTestDatabase.CreateFreshStoreAsync(historyPolicy);

    // A second store on the same test database with the failpoint armed - no wipe, so it shares the state
    // the test sets up through the normal store.
    protected override ValueTask<IJobStore?> CreateFaultArmedStoreAsync(string failpoint)
        => new(new OracleJobStore(new OracleStoreOptions
        {
            ConnectionString = OracleTestDatabase.ConnectionString,
            FaultHook = (name, _) => name == failpoint
                ? throw new FaultInjectedException(failpoint)
                : Task.CompletedTask,
        }));

    // A second store on the same test database whose failpoint hook parks (rather than throws), so a test
    // can pin the first-config interleaving deterministically.
    protected override ValueTask<IJobStore?> CreateInterleavingStoreAsync(
        Func<string, CancellationToken, Task> onFailpoint)
        => new(new OracleJobStore(new OracleStoreOptions
        {
            ConnectionString = OracleTestDatabase.ConnectionString,
            FaultHook = (name, ct) => onFailpoint(name, ct),
        }));

    // Holds the queue_locks anchor row FOR UPDATE on its own connection+transaction, committing it on
    // disposal, so a test can pin the first-config serialization window. AcquireQueueConfigLockAsync
    // materializes this per-queue anchor and locks it FOR UPDATE, so holding it here blocks a concurrent
    // first pause/limit until release.
    protected override async ValueTask<IAsyncDisposable?> HoldQueueConfigLockAsync(string queue)
    {
        var connection = new OracleConnection(OracleTestDatabase.ConnectionString);
        await connection.OpenAsync();
        var transaction = (OracleTransaction)await connection.BeginTransactionAsync();
        await using (var ensure = new OracleCommand { Connection = connection, Transaction = transaction, BindByName = true })
        {
            ensure.CommandText =
                """
                INSERT INTO backwave.queue_locks (queue)
                SELECT :queue FROM dual
                WHERE NOT EXISTS (SELECT 1 FROM backwave.queue_locks WHERE queue = :queue)
                """;
            ensure.Parameters.Add(new OracleParameter("queue", OracleDbType.Varchar2) { Value = queue });
            await ensure.ExecuteNonQueryAsync();
        }
        await using (var applock = new OracleCommand { Connection = connection, Transaction = transaction, BindByName = true })
        {
            applock.CommandText = "SELECT queue FROM backwave.queue_locks WHERE queue = :queue FOR UPDATE";
            applock.Parameters.Add(new OracleParameter("queue", OracleDbType.Varchar2) { Value = queue });
            await using var reader = await applock.ExecuteReaderAsync();
            while (await reader.ReadAsync())
            {
            }
        }
        return new HeldRow(connection, transaction);
    }

    // Holds an uncommitted duplicate job_tags row on its own connection+transaction, committing it on
    // disposal, so a test can pin the concurrent-duplicate window on the store's tag insert. Empty key/value
    // are encoded to the CHR(1) sentinel exactly as the store does, so the held row collides with the one
    // the store writes.
    protected override async ValueTask<IAsyncDisposable?> HoldTagRowAsync(Guid jobId, JobTag tag)
    {
        var connection = new OracleConnection(OracleTestDatabase.ConnectionString);
        await connection.OpenAsync();
        var transaction = (OracleTransaction)await connection.BeginTransactionAsync();
        await using (var insert = new OracleCommand { Connection = connection, Transaction = transaction, BindByName = true })
        {
            insert.CommandText = "INSERT INTO backwave.job_tags (job_id, key, value) VALUES (:id, :key, :value)";
            insert.Parameters.Add(new OracleParameter("id", OracleDbType.Raw) { Size = 16, Value = jobId.ToByteArray() });
            insert.Parameters.Add(new OracleParameter("key", OracleDbType.Varchar2) { Value = EncodeTag(tag.Key) });
            insert.Parameters.Add(new OracleParameter("value", OracleDbType.Varchar2) { Value = EncodeTag(tag.Value) });
            await insert.ExecuteNonQueryAsync();
        }
        return new HeldRow(connection, transaction);
    }

    // The workflow_edges twin.
    protected override async ValueTask<IAsyncDisposable?> HoldEdgeRowAsync(Guid workflowId, Guid parentId, Guid childId)
    {
        var connection = new OracleConnection(OracleTestDatabase.ConnectionString);
        await connection.OpenAsync();
        var transaction = (OracleTransaction)await connection.BeginTransactionAsync();
        await using (var insert = new OracleCommand { Connection = connection, Transaction = transaction, BindByName = true })
        {
            insert.CommandText =
                "INSERT INTO backwave.workflow_edges (workflow_id, parent_id, child_id) VALUES (:w, :p, :c)";
            insert.Parameters.Add(new OracleParameter("w", OracleDbType.Raw) { Size = 16, Value = workflowId.ToByteArray() });
            insert.Parameters.Add(new OracleParameter("p", OracleDbType.Raw) { Size = 16, Value = parentId.ToByteArray() });
            insert.Parameters.Add(new OracleParameter("c", OracleDbType.Raw) { Size = 16, Value = childId.ToByteArray() });
            await insert.ExecuteNonQueryAsync();
        }
        return new HeldRow(connection, transaction);
    }

    // Rewrites one job's state column out of band, past every path the store owns, so the read
    // meets a value outside JobState. Only an external writer can produce that value.
    protected override async ValueTask<bool> TryStoreUndefinedJobStateAsync(Guid jobId, int state)
    {
        await using var connection = new OracleConnection(OracleTestDatabase.ConnectionString);
        await connection.OpenAsync();
        await using var update = new OracleCommand { Connection = connection, BindByName = true };
        update.CommandText = "UPDATE backwave.jobs SET state = :state WHERE job_id = :id";
        update.Parameters.Add(new OracleParameter("state", OracleDbType.Int32) { Value = state });
        update.Parameters.Add(new OracleParameter("id", OracleDbType.Raw) { Size = 16, Value = jobId.ToByteArray() });
        return await update.ExecuteNonQueryAsync() == 1;
    }

    protected override DbTransaction BeginTransaction(IJobStore store)
    {
        // The caller's own ADO.NET transaction on the caller's own connection - exactly the shape
        // application code uses for Transactional Enqueue.
        var connection = new OracleConnection(OracleTestDatabase.ConnectionString);
        _callerConnections.Add(connection);
        connection.Open();
        return connection.BeginTransaction();
    }

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        foreach (var connection in _callerConnections)
        {
            await connection.DisposeAsync();
        }
    }

    // Oracle folds an empty string to NULL, but key/value are NOT NULL PK columns, so an empty Tag key or
    // value is stored as the CHR(1) control character - the same encoding OracleJobStore applies.
    private static string EncodeTag(string value) => value.Length == 0 ? "\u0001" : value;

    private sealed class HeldRow(OracleConnection connection, OracleTransaction transaction) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            await transaction.CommitAsync();
            await transaction.DisposeAsync();
            await connection.DisposeAsync();
        }
    }
}
