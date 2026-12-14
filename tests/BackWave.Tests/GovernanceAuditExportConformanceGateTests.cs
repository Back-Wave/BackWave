using System.Data;
using System.Data.Common;
using BackWave.Conformance;
using BackWave.Storage;
using BackWave.Storage.InMemory;
using Xunit.Abstractions;
using Xunit.Sdk;

namespace BackWave.Tests;

/// <summary>
/// Proves the governance audit export clauses can fail. Each planted fault breaks one guarantee of the export
/// cursor and must turn its clause red; the same store with no fault passes every clause, so each red comes from
/// the planted fault alone. A store without the capability skips the clauses and says so.
/// </summary>
public sealed class GovernanceAuditExportConformanceGateTests
{
    public enum Fault
    {
        None,
        ClaimsPastTheCommitHorizon,
        WaitsForASkippedSequence,
        SharesTheLeaseAcrossWorkers,
        AcceptsAStaleReport,
        KeepsTheLeaseAtItsExpiry,
        AdvancesTheCursorOnClaim,
        MovesTheCursorBack,
        PurgesPastTheExporterCursor,
        KeepsARemovedExporter,
        AcceptsTheHoldersReportPastItsExpiry,
        KeepsTheLeaseWhenTheHolderClaimsAgain,
        AcceptsALeaseThatIsNotPositive,
        TruncatesAnOverlongExporterId,
        ListsExportersIgnoringCase,
        StaysHeldBackUntilTheNextWrite,
        AcceptsAnEmptyExporterId,
        AcceptsAnEmptyWorkerIdOnTheClaim,
        AcceptsAnEmptyWorkerIdOnTheReport,
    }

    /// <summary>How the planted store's appends meet a caller transaction that holds an earlier record open.</summary>
    public enum Writers
    {
        /// <summary>A later append commits while the caller transaction is open, as on the In-Memory store.</summary>
        Concurrent,

        /// <summary>A later append waits until the caller transaction ends.</summary>
        Serialized,

        /// <summary>A later append waits <see cref="BusyTimeout"/> for the caller transaction, then throws.</summary>
        SerializedWithAShortBusyTimeout,
    }

    private static readonly TimeSpan SlowAppend = TimeSpan.FromSeconds(2.5);
    private static readonly TimeSpan BusyTimeout = TimeSpan.FromMilliseconds(100);

    private static readonly Dictionary<string, Func<ConformanceSuite, Task>> Clauses = new()
    {
        ["late commit"] = s => s.Clause_5_19_GovernanceAudit_TheExportCursor_NeverPassesARecordThatCommitsLate(),
        ["rollback"] = s => s.Clause_5_19_GovernanceAudit_TheExportCursor_CatchesUpWhenAnOpenWriteRollsBack(),
        ["lease"] = s => s.Clause_5_19_GovernanceAudit_TheExportClaim_IsLeased_AndOnlyItsHolderMovesTheCursor(),
        ["held batch"] = s => s.Clause_5_19_GovernanceAudit_AnUnreportedBatch_HoldsTheCursor_AndTheNextClaimResumesFromIt(),
        ["purge floor"] = s => s.Clause_5_19_GovernanceAudit_ThePurge_StopsAtTheLowestExporterCursor_AndARemovedExporterStopsBlockingIt(),
    };

    public static TheoryData<Fault, string> PlantedFaults => new()
    {
        { Fault.ClaimsPastTheCommitHorizon, "late commit" },
        { Fault.WaitsForASkippedSequence, "rollback" },
        { Fault.SharesTheLeaseAcrossWorkers, "lease" },
        { Fault.AcceptsAStaleReport, "lease" },
        { Fault.KeepsTheLeaseAtItsExpiry, "lease" },
        { Fault.AdvancesTheCursorOnClaim, "held batch" },
        { Fault.MovesTheCursorBack, "held batch" },
        { Fault.PurgesPastTheExporterCursor, "purge floor" },
        { Fault.KeepsARemovedExporter, "purge floor" },
        { Fault.AcceptsTheHoldersReportPastItsExpiry, "lease" },
        { Fault.KeepsTheLeaseWhenTheHolderClaimsAgain, "lease" },
        { Fault.AcceptsALeaseThatIsNotPositive, "lease" },
        { Fault.TruncatesAnOverlongExporterId, "held batch" },
        { Fault.ListsExportersIgnoringCase, "held batch" },
        { Fault.StaysHeldBackUntilTheNextWrite, "rollback" },
        { Fault.AcceptsAnEmptyExporterId, "held batch" },
        { Fault.AcceptsAnEmptyWorkerIdOnTheClaim, "held batch" },
        { Fault.AcceptsAnEmptyWorkerIdOnTheReport, "held batch" },
    };

    public static TheoryData<Fault, string> HorizonFaults => new()
    {
        { Fault.ClaimsPastTheCommitHorizon, "late commit" },
        { Fault.StaysHeldBackUntilTheNextWrite, "rollback" },
    };

    public static TheoryData<string> EveryClause => [.. Clauses.Keys];

    [Theory]
    [MemberData(nameof(PlantedFaults))]
    public async Task APlantedFault_TurnsItsClauseRed(Fault fault, string clause)
    {
        await Assert.ThrowsAnyAsync<XunitException>(() => Clauses[clause](new PlantedSuite(fault)));
    }

    /// <summary>A later append slower than any short wait still meets the open transaction, so the horizon is tested.</summary>
    [Theory]
    [MemberData(nameof(HorizonFaults))]
    public async Task AHorizonFault_TurnsItsClauseRed_EvenBehindASlowLaterAppend(Fault fault, string clause)
    {
        await Assert.ThrowsAnyAsync<XunitException>(() => Clauses[clause](new PlantedSuite(fault, slowLaterAppend: true)));
    }

    [Theory]
    [MemberData(nameof(EveryClause))]
    public async Task TheUnfaultedStore_PassesEveryClause(string clause)
    {
        var output = new RecordingOutput();

        await Clauses[clause](new PlantedSuite(Fault.None, output));

        Assert.Empty(output.Lines);
    }

    [Theory]
    [InlineData("late commit")]
    [InlineData("rollback")]
    public async Task AStoreThatDeclaresSerializedWriters_ButCommitsPastAnOpenWrite_FailsTheClause(string clause)
    {
        var failure = await Assert.ThrowsAnyAsync<XunitException>(
            () => Clauses[clause](new PlantedSuite(Fault.None, declaresSerializedWriters: true)));

        Assert.Contains("declares SerializedWriters", failure.Message);
    }

    [Theory]
    [InlineData("late commit")]
    [InlineData("rollback")]
    public async Task AStoreThatSerializesWriters_AndDeclaresIt_PassesTheClause_AndSaysSo(string clause)
    {
        var output = new RecordingOutput();

        await Clauses[clause](new PlantedSuite(Fault.None, output, writers: Writers.Serialized, declaresSerializedWriters: true));

        var line = Assert.Single(output.Lines);
        Assert.StartsWith("note: SerializedWriters is declared", line);
    }

    [Theory]
    [InlineData("late commit")]
    [InlineData("rollback")]
    public async Task AStoreWhoseWriteGivesUpOnTheOpenTransaction_FailsTheClause_AndNamesSerializedWriters(string clause)
    {
        var failure = await Assert.ThrowsAnyAsync<XunitException>(
            () => Clauses[clause](new PlantedSuite(Fault.None, writers: Writers.SerializedWithAShortBusyTimeout)));

        Assert.Contains("declares SerializedWriters", failure.Message);
    }

    [Theory]
    [MemberData(nameof(EveryClause))]
    public async Task AStoreWithoutTheCapability_SkipsEveryClause_AndSaysSo(string clause)
    {
        var output = new RecordingOutput();

        await Clauses[clause](new WithoutGovernanceAudit(output));

        var line = Assert.Single(output.Lines);
        Assert.StartsWith("skipped: GovernanceAudit not declared", line);
    }

    private sealed class PlantedSuite(
        Fault fault, ITestOutputHelper? output = null, bool slowLaterAppend = false, Writers writers = Writers.Concurrent,
        bool declaresSerializedWriters = false)
        : ConformanceSuite(output ?? new RecordingOutput())
    {
        protected override ConformanceCapabilities Capabilities => declaresSerializedWriters
            ? ConformanceCapabilities.GovernanceAudit | ConformanceCapabilities.SerializedWriters
            : ConformanceCapabilities.GovernanceAudit;

        protected override ValueTask<IJobStore> CreateStoreAsync(JobHistoryPolicy historyPolicy)
            => ValueTask.FromResult<IJobStore>(new PlantedExportStore(new InMemoryJobStore(historyPolicy: historyPolicy), fault, slowLaterAppend, writers));

        protected override DbTransaction BeginTransaction(IJobStore store) => ((PlantedExportStore)store).BeginTransaction();
    }

    private sealed class WithoutGovernanceAudit(ITestOutputHelper output) : ConformanceSuite(output)
    {
        protected override ConformanceCapabilities Capabilities => ConformanceCapabilities.None;

        protected override ValueTask<IJobStore> CreateStoreAsync(JobHistoryPolicy historyPolicy)
            => ValueTask.FromResult<IJobStore>(new DelegatingJobStore(new InMemoryJobStore(historyPolicy: historyPolicy)));
    }

    /// <summary>
    /// The In-Memory store's export cursor with one planted fault, and an append outside a transaction that takes
    /// <see cref="SlowAppend"/> when <paramref name="slowLaterAppend"/> is set. With <see cref="Fault.None"/> and
    /// <see cref="Writers.Concurrent"/> every call forwards unchanged.
    /// </summary>
    private sealed class PlantedExportStore(InMemoryJobStore memory, Fault fault, bool slowLaterAppend, Writers writers)
        : DelegatingJobStore(memory), IJobStore, IGovernanceAuditStore
    {
        private const string SharedWorker = "$shared";
        private const string Substitute = "$substitute";
        private readonly SemaphoreSlim _writeLock = new(1, 1);
        private bool _heldBack;

        /// <summary>A caller transaction, which holds the write lock until it ends unless writers are concurrent.</summary>
        public DbTransaction BeginTransaction()
        {
            if (writers == Writers.Concurrent)
            {
                return memory.BeginTransaction();
            }
            _writeLock.Wait();
            return new WriteLockTransaction(memory.BeginTransaction(), _writeLock);
        }

        public async ValueTask<GovernanceExportClaim> ClaimGovernanceExportAsync(
            GovernanceExportClaimRequest request, CancellationToken cancellationToken = default)
        {
            var held = (await memory.ListGovernanceExportersAsync(cancellationToken)).FirstOrDefault(e => e.ExporterId == request.ExporterId);
            var maxId = memory.Bounds.MaxGovernanceTextLength;
            var claim = await memory.ClaimGovernanceExportAsync(
                fault switch
                {
                    Fault.SharesTheLeaseAcrossWorkers => request with { WorkerId = SharedWorker },
                    Fault.KeepsTheLeaseAtItsExpiry => request with { Now = request.Now - TimeSpan.FromTicks(1) },
                    Fault.KeepsTheLeaseWhenTheHolderClaimsAgain when held?.LeaseOwner == request.WorkerId && held.LeaseExpiry > request.Now
                        => request with { Now = held.LeaseExpiry - request.Lease },
                    Fault.AcceptsALeaseThatIsNotPositive when request.Lease <= TimeSpan.Zero => request with { Lease = TimeSpan.FromTicks(1) },
                    Fault.TruncatesAnOverlongExporterId when request.ExporterId.Length > maxId => request with { ExporterId = request.ExporterId[..maxId] },
                    Fault.AcceptsAnEmptyExporterId when request.ExporterId.Length == 0 => request with { ExporterId = Substitute },
                    Fault.AcceptsAnEmptyWorkerIdOnTheClaim when request.WorkerId.Length == 0 => request with { WorkerId = Substitute },
                    _ => request,
                },
                cancellationToken);
            if (!claim.Acquired)
            {
                return claim;
            }
            switch (fault)
            {
                case Fault.ClaimsPastTheCommitHorizon:
                    var visible = await memory.ListGovernanceRecordsAsync(
                        new GovernanceRecordQuery { After = claim.Cursor, Limit = request.MaxRecords }, cancellationToken);
                    return claim with { Records = visible };
                case Fault.WaitsForASkippedSequence:
                    return claim with { Records = [.. claim.Records.TakeWhile((row, i) => row.Sequence == claim.Cursor + 1 + i)] };
                case Fault.StaysHeldBackUntilTheNextWrite:
                    if (_heldBack)
                    {
                        return claim with { Records = [] };
                    }
                    var committed = await memory.ListGovernanceRecordsAsync(
                        new GovernanceRecordQuery { After = claim.Cursor, Limit = request.MaxRecords }, cancellationToken);
                    _heldBack = committed.Count > claim.Records.Count;
                    return claim;
                case Fault.AdvancesTheCursorOnClaim when claim.Records.Count > 0:
                    await memory.ReportGovernanceExportAsync(request.ExporterId, request.WorkerId, claim.Records[^1].Sequence, request.Now, cancellationToken);
                    return claim;
                default:
                    return claim;
            }
        }

        public async ValueTask<GovernanceExportReportResult> ReportGovernanceExportAsync(
            string exporterId, string workerId, long exportedThrough, DateTimeOffset now, CancellationToken cancellationToken = default)
        {
            if (fault == Fault.SharesTheLeaseAcrossWorkers)
            {
                workerId = SharedWorker;
            }
            if (fault == Fault.AcceptsAnEmptyWorkerIdOnTheReport && workerId.Length == 0)
            {
                workerId = Substitute;
            }
            var exporter = (await memory.ListGovernanceExportersAsync(cancellationToken)).FirstOrDefault(e => e.ExporterId == exporterId);
            if (fault == Fault.MovesTheCursorBack && exporter is not null && exportedThrough < exporter.Cursor)
            {
                await memory.RemoveGovernanceExporterAsync(exporterId, cancellationToken);
                await memory.ClaimGovernanceExportAsync(new GovernanceExportClaimRequest(exporterId, workerId, 1, exporter.LeaseExpiry - now, now), cancellationToken);
            }
            var result = await memory.ReportGovernanceExportAsync(exporterId, workerId, exportedThrough, now, cancellationToken);
            var replay = result == GovernanceExportReportResult.FenceRejected && exporter is not null && fault switch
            {
                Fault.AcceptsAStaleReport => true,
                Fault.AcceptsTheHoldersReportPastItsExpiry => exporter.LeaseOwner == workerId,
                _ => false,
            };
            return replay
                ? await memory.ReportGovernanceExportAsync(exporterId, exporter!.LeaseOwner, exportedThrough, exporter.LeaseExpiry - TimeSpan.FromTicks(1), cancellationToken)
                : result;
        }

        public async ValueTask<IReadOnlyList<GovernanceExporterRow>> ListGovernanceExportersAsync(CancellationToken cancellationToken = default)
        {
            var exporters = await memory.ListGovernanceExportersAsync(cancellationToken);
            return fault == Fault.ListsExportersIgnoringCase ? [.. exporters.OrderBy(e => e.ExporterId, StringComparer.OrdinalIgnoreCase)] : exporters;
        }

        public async ValueTask<bool> RemoveGovernanceExporterAsync(string exporterId, CancellationToken cancellationToken = default)
            => fault == Fault.KeepsARemovedExporter
                ? (await memory.ListGovernanceExportersAsync(cancellationToken)).Any(e => e.ExporterId == exporterId)
                : await memory.RemoveGovernanceExporterAsync(exporterId, cancellationToken);

        public async ValueTask<int> PurgeGovernanceRecordsAsync(DateTimeOffset cutoff, int maxRecords, CancellationToken cancellationToken = default)
        {
            if (fault == Fault.PurgesPastTheExporterCursor)
            {
                foreach (var exporter in await memory.ListGovernanceExportersAsync(cancellationToken))
                {
                    await memory.RemoveGovernanceExporterAsync(exporter.ExporterId, cancellationToken);
                }
            }
            return await memory.PurgeGovernanceRecordsAsync(cutoff, maxRecords, cancellationToken);
        }

        public ValueTask<GovernanceWriteResult> RecordDecisionAsync(
            GovernanceRecord decision, DateTimeOffset now, DbTransaction? transaction = null, CancellationToken cancellationToken = default)
            => memory.RecordDecisionAsync(decision, now, transaction, cancellationToken);

        public async ValueTask<IReadOnlyList<GovernanceWriteResult>> AppendGovernanceRecordsAsync(
            IReadOnlyList<GovernanceRecord> records, DateTimeOffset now, DbTransaction? transaction = null, CancellationToken cancellationToken = default)
        {
            if (transaction is WriteLockTransaction locked)
            {
                return await memory.AppendGovernanceRecordsAsync(records, now, locked.Inner, cancellationToken);
            }
            if (slowLaterAppend && transaction is null)
            {
                await Task.Delay(SlowAppend, cancellationToken);
            }
            _heldBack = false;
            if (writers == Writers.Concurrent)
            {
                return await memory.AppendGovernanceRecordsAsync(records, now, transaction, cancellationToken);
            }
            var busyTimeout = writers == Writers.Serialized ? Timeout.InfiniteTimeSpan : BusyTimeout;
            if (!await _writeLock.WaitAsync(busyTimeout, cancellationToken))
            {
                throw new TimeoutException("The write lock is held by an open transaction.");
            }
            try
            {
                return await memory.AppendGovernanceRecordsAsync(records, now, null, cancellationToken);
            }
            finally
            {
                _writeLock.Release();
            }
        }

        public ValueTask<IReadOnlyList<GovernanceRecordRow>> ListGovernanceRecordsAsync(GovernanceRecordQuery query, CancellationToken cancellationToken = default)
            => memory.ListGovernanceRecordsAsync(query, cancellationToken);

        public ValueTask<IReadOnlyList<GovernanceRecordRow>> ListOpenDispatchesAsync(
            Guid? executionId, long after, int limit, CancellationToken cancellationToken = default)
            => memory.ListOpenDispatchesAsync(executionId, after, limit, cancellationToken);

        public ValueTask<GovernanceHoldPlaceResult> PlaceGovernanceHoldAsync(
            GovernanceHold hold, DateTimeOffset now, DbTransaction? transaction = null, CancellationToken cancellationToken = default)
            => memory.PlaceGovernanceHoldAsync(hold, now, transaction, cancellationToken);

        public ValueTask<GovernanceHoldReleaseResult> ReleaseGovernanceHoldAsync(
            Guid holdId, string actor, DateTimeOffset now, DbTransaction? transaction = null, CancellationToken cancellationToken = default)
            => memory.ReleaseGovernanceHoldAsync(holdId, actor, now, transaction, cancellationToken);

        public ValueTask<GovernanceHoldRow?> GetGovernanceHoldAsync(Guid holdId, CancellationToken cancellationToken = default)
            => memory.GetGovernanceHoldAsync(holdId, cancellationToken);
    }

    /// <summary>An In-Memory caller transaction that holds the planted store's write lock until it ends.</summary>
    private sealed class WriteLockTransaction(InMemoryTransaction inner, SemaphoreSlim writeLock) : DbTransaction
    {
        private int _ended;

        public InMemoryTransaction Inner => inner;

        public override IsolationLevel IsolationLevel => inner.IsolationLevel;

        protected override DbConnection? DbConnection => null;

        public override void Commit()
        {
            inner.Commit();
            End();
        }

        public override void Rollback()
        {
            inner.Rollback();
            End();
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                inner.Dispose();
                End();
            }
            base.Dispose(disposing);
        }

        private void End()
        {
            if (Interlocked.Exchange(ref _ended, 1) == 0)
            {
                writeLock.Release();
            }
        }
    }

    private sealed class RecordingOutput : ITestOutputHelper
    {
        public List<string> Lines { get; } = [];

        public void WriteLine(string message) => Lines.Add(message);

        public void WriteLine(string format, params object[] args) => Lines.Add(string.Format(format, args));
    }
}
