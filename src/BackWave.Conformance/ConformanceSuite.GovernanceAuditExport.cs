using BackWave.Storage;

namespace BackWave.Conformance;

public abstract partial class ConformanceSuite
{
    // ── §5.19 Governance audit: the export cursor ───────────────────────────────

    private static readonly TimeSpan ExportLease = TimeSpan.FromSeconds(30);

    private static ValueTask<GovernanceExportClaim> ClaimExportAsync(
        IGovernanceAuditStore audit, string exporterId, DateTimeOffset now, string workerId = "w1", int maxRecords = 2)
        => audit.ClaimGovernanceExportAsync(new GovernanceExportClaimRequest(exporterId, workerId, maxRecords, ExportLease, now));

    /// <summary>Claims and reports every batch of <paramref name="exporterId"/> that is due, and returns what it exported.</summary>
    private static async Task<List<GovernanceRecordRow>> ExportDueAsync(IGovernanceAuditStore audit, string exporterId, DateTimeOffset now)
    {
        var exported = new List<GovernanceRecordRow>();
        for (var round = 0; round < 50; round++)
        {
            var claim = await ClaimExportAsync(audit, exporterId, now);
            Assert.True(claim.Acquired, $"Worker w1 could not claim exporter {exporterId}, whose lease it holds.");
            if (claim.Records.Count == 0)
            {
                return exported;
            }
            exported.AddRange(claim.Records);
            Assert.Equal(
                GovernanceExportReportResult.Applied,
                await audit.ReportGovernanceExportAsync(exporterId, "w1", claim.Records[^1].Sequence, now));
        }
        Assert.Fail($"Exporter {exporterId} still had records to claim after 50 rounds.");
        return exported;
    }

    /// <summary>
    /// Appends <paramref name="record"/> outside the caller transaction that holds an earlier record open, and
    /// waits for it, so the caller transaction is still open when it returns. A store whose append waits for that
    /// transaction, or gives up on it, fails here instead of hanging, unless it declares
    /// <see cref="ConformanceCapabilities.SerializedWriters"/>.
    /// </summary>
    private static async Task AppendPastAnOpenWriteAsync(IGovernanceAuditStore audit, GovernanceRecord record)
    {
        const string Hint = $"A store whose writes wait for an open transaction declares {nameof(ConformanceCapabilities.SerializedWriters)}.";
        var append = Task.Run(async () => await audit.AppendGovernanceRecordsAsync([record], T0));
        if (await Task.WhenAny(append, Task.Delay(TimeSpan.FromSeconds(30))) != append)
        {
            Assert.Fail($"An append outside a caller transaction did not return in 30 s while that transaction held an earlier record open. {Hint}");
        }
        IReadOnlyList<GovernanceWriteResult> written = [];
        try
        {
            written = await append;
        }
        catch (Exception exception)
        {
            Assert.Fail($"An append outside a caller transaction threw while that transaction held an earlier record open: {exception.Message} {Hint}");
        }
        Assert.Equal(GovernanceWriteResult.Recorded, Assert.Single(written));
    }

    /// <summary>
    /// Starts an append of <paramref name="record"/> outside the caller transaction that holds an earlier record
    /// open, for a store that declares <see cref="ConformanceCapabilities.SerializedWriters"/>, and fails if the
    /// append returns within a probe shorter than SQLite's default busy timeout. The caller then ends its
    /// transaction and awaits the returned append.
    /// </summary>
    private async Task<Task<IReadOnlyList<GovernanceWriteResult>>> AppendBehindAnOpenWriteAsync(
        IGovernanceAuditStore audit, GovernanceRecord record, string clause)
    {
        _output?.WriteLine(
            $"note: {ConformanceCapabilities.SerializedWriters} is declared, so the clause checks that a later write waits "
            + $"for the open caller transaction, and ends that transaction before it claims ({clause})");
        var append = Task.Run(async () => await audit.AppendGovernanceRecordsAsync([record], T0));
        if (await Task.WhenAny(append, Task.Delay(TimeSpan.FromSeconds(1))) == append)
        {
            var ended = append.IsCompletedSuccessfully ? "committed"
                : append.Exception is { } fault ? $"threw ({fault.GetBaseException().Message})"
                : "was cancelled";
            Assert.Fail(
                $"The store declares {ConformanceCapabilities.SerializedWriters}, but an append outside a caller transaction "
                + $"{ended} within 1 s while that transaction held an earlier record open.");
        }
        return append;
    }

    private static async Task<long> ExportCursorAsync(IGovernanceAuditStore audit, string exporterId)
        => Assert.Single(await audit.ListGovernanceExportersAsync(), e => e.ExporterId == exporterId).Cursor;

    /// <summary>
    /// Certifies that the export cursor never passes a record whose transaction is still open. A record appended
    /// in a caller transaction may hold a lower sequence than a later record that commits first. Whatever the
    /// exporter claims meanwhile, once the caller commits, the held record is still exported, and the cursor then
    /// reaches the last sequence. The claim runs while the caller transaction is still open, unless the store
    /// declares <see cref="ConformanceCapabilities.SerializedWriters"/>: then the clause checks that the later
    /// append waits for the caller transaction, commits, and certifies the same export and cursor.
    /// </summary>
    [Fact]
    public async Task Clause_5_19_GovernanceAudit_TheExportCursor_NeverPassesARecordThatCommitsLate()
    {
        var store = await CreateStoreAsync();
        if (!ProvidesGovernanceAudit(store, out var audit) || !store.SupportsTransactionalEnqueue)
        {
            return;
        }
        Assert.Empty((await ClaimExportAsync(audit, "siem", T0)).Records);
        var held = AuditRecord();
        var later = AuditRecord();
        var exported = new List<GovernanceRecordRow>();

        using (var transaction = BeginTransaction(store))
        {
            Assert.Equal(GovernanceWriteResult.Recorded, (await audit.AppendGovernanceRecordsAsync([held], T0, transaction))[0]);
            if (Capabilities.HasFlag(ConformanceCapabilities.SerializedWriters))
            {
                var append = await AppendBehindAnOpenWriteAsync(
                    audit, later, nameof(Clause_5_19_GovernanceAudit_TheExportCursor_NeverPassesARecordThatCommitsLate));
                transaction.Commit();
                Assert.Equal(GovernanceWriteResult.Recorded, (await append)[0]);
            }
            else
            {
                await AppendPastAnOpenWriteAsync(audit, later);
                exported.AddRange(await ExportDueAsync(audit, "siem", T0));
                Assert.All(exported, row => Assert.Equal(later.RecordId, row.Record.RecordId));
                transaction.Commit();
            }
        }

        exported.AddRange(await ExportDueAsync(audit, "siem", T0));
        var ids = exported.Select(row => row.Record.RecordId).ToList();
        Assert.Contains(held.RecordId, ids);
        Assert.Contains(later.RecordId, ids);
        Assert.Equal(exported.Max(row => row.Sequence), await ExportCursorAsync(audit, "siem"));
    }

    /// <summary>
    /// Certifies that the export cursor reaches the last record without another write. A record appended in a
    /// caller transaction holds back the export while a later record commits, and then the caller rolls back.
    /// The exporter then gets the later record, and its cursor is at that record's sequence. The claim that the
    /// open write holds back runs before the rollback, unless the store declares
    /// <see cref="ConformanceCapabilities.SerializedWriters"/>: then the clause checks that the later append waits
    /// for the caller transaction, rolls back, and certifies the same export and cursor.
    /// </summary>
    [Fact]
    public async Task Clause_5_19_GovernanceAudit_TheExportCursor_CatchesUpWhenAnOpenWriteRollsBack()
    {
        var store = await CreateStoreAsync();
        if (!ProvidesGovernanceAudit(store, out var audit) || !store.SupportsTransactionalEnqueue)
        {
            return;
        }
        Assert.Empty((await ClaimExportAsync(audit, "siem", T0)).Records);
        var rolledBack = AuditRecord();
        var later = AuditRecord();
        var exported = new List<GovernanceRecordRow>();

        using (var transaction = BeginTransaction(store))
        {
            Assert.Equal(GovernanceWriteResult.Recorded, (await audit.AppendGovernanceRecordsAsync([rolledBack], T0, transaction))[0]);
            if (Capabilities.HasFlag(ConformanceCapabilities.SerializedWriters))
            {
                var append = await AppendBehindAnOpenWriteAsync(
                    audit, later, nameof(Clause_5_19_GovernanceAudit_TheExportCursor_CatchesUpWhenAnOpenWriteRollsBack));
                transaction.Rollback();
                Assert.Equal(GovernanceWriteResult.Recorded, (await append)[0]);
            }
            else
            {
                await AppendPastAnOpenWriteAsync(audit, later);
                exported.AddRange(await ExportDueAsync(audit, "siem", T0));
                transaction.Rollback();
            }
        }

        exported.AddRange(await ExportDueAsync(audit, "siem", T0));
        var only = Assert.Single(exported);
        Assert.Equal(later.RecordId, only.Record.RecordId);
        Assert.Equal(only.Sequence, await ExportCursorAsync(audit, "siem"));
    }

    /// <summary>
    /// Certifies the export lease. While one worker's lease is live, another worker's claim is not acquired and
    /// its report is refused. The holder's claim renews the lease from its own instant. A lease is dead at its
    /// expiry instant: the holder's own report then is refused even when no one took the exporter over, another
    /// worker claims the same records, because the first never reported them, and the first worker's late report
    /// is refused. A report on an exporter that was never claimed names it unknown. A lease that is not positive
    /// throws. The exporter reads back with its cursor and its lease.
    /// </summary>
    [Fact]
    public async Task Clause_5_19_GovernanceAudit_TheExportClaim_IsLeased_AndOnlyItsHolderMovesTheCursor()
    {
        var store = await CreateStoreAsync();
        if (!ProvidesGovernanceAudit(store, out var audit))
        {
            return;
        }
        await audit.AppendGovernanceRecordsAsync([AuditRecord(), AuditRecord(), AuditRecord()], T0);
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(async () => await audit.ClaimGovernanceExportAsync(
            new GovernanceExportClaimRequest("siem", "w1", 2, TimeSpan.Zero, T0)));

        var first = await ClaimExportAsync(audit, "siem", T0, "w1");
        Assert.True(first.Acquired);
        Assert.Equal(2, first.Records.Count);

        var second = await ClaimExportAsync(audit, "siem", T0.AddSeconds(1), "w2");
        Assert.False(second.Acquired);
        Assert.Empty(second.Records);
        Assert.Equal(
            GovernanceExportReportResult.FenceRejected,
            await audit.ReportGovernanceExportAsync("siem", "w2", first.Records[^1].Sequence, T0.AddSeconds(1)));
        Assert.Equal(0, await ExportCursorAsync(audit, "siem"));

        var renewedAt = T0.AddSeconds(10);
        Assert.True((await ClaimExportAsync(audit, "siem", renewedAt, "w1")).Acquired);
        Assert.False((await ClaimExportAsync(audit, "siem", T0 + ExportLease, "w2")).Acquired);

        var expiry = renewedAt + ExportLease;
        Assert.Equal(
            GovernanceExportReportResult.FenceRejected,
            await audit.ReportGovernanceExportAsync("siem", "w1", first.Records[^1].Sequence, expiry));
        Assert.Equal(0, await ExportCursorAsync(audit, "siem"));

        var takeover = await ClaimExportAsync(audit, "siem", expiry, "w2");
        Assert.True(takeover.Acquired);
        Assert.Equal(first.Records.Select(r => r.Record.RecordId), takeover.Records.Select(r => r.Record.RecordId));
        Assert.Equal(
            GovernanceExportReportResult.FenceRejected,
            await audit.ReportGovernanceExportAsync("siem", "w1", first.Records[^1].Sequence, expiry));
        Assert.Equal(
            GovernanceExportReportResult.Applied,
            await audit.ReportGovernanceExportAsync("siem", "w2", takeover.Records[^1].Sequence, expiry));
        Assert.Equal(
            GovernanceExportReportResult.UnknownExporter,
            await audit.ReportGovernanceExportAsync("archive", "w2", takeover.Records[^1].Sequence, expiry));

        Assert.Equal(
            new GovernanceExporterRow("siem", takeover.Records[^1].Sequence, "w2", expiry + ExportLease),
            Assert.Single(await audit.ListGovernanceExportersAsync()));
    }

    /// <summary>
    /// Certifies that only a report moves the export cursor. A batch that is never reported, as when the sink
    /// fails, is claimed again from the same cursor. After the report, the next claim resumes after the batch. A
    /// report of an earlier sequence never moves the cursor back. A batch below 1 throws, and a larger one than
    /// <see cref="StoreBounds.MaxMonitorPageSize"/> is clamped. An exporter id up to
    /// <see cref="StoreBounds.MaxGovernanceTextLength"/> characters is kept whole, and a longer one throws. An empty
    /// exporter id and an empty worker id throw. The exporters list by id, ordinally.
    /// </summary>
    [Fact]
    public async Task Clause_5_19_GovernanceAudit_AnUnreportedBatch_HoldsTheCursor_AndTheNextClaimResumesFromIt()
    {
        var store = await CreateStoreAsync();
        if (!ProvidesGovernanceAudit(store, out var audit))
        {
            return;
        }
        var records = new[] { AuditRecord(), AuditRecord(), AuditRecord() };
        await audit.AppendGovernanceRecordsAsync(records, T0);

        var failed = await ClaimExportAsync(audit, "siem", T0);
        var retried = await ClaimExportAsync(audit, "siem", T0.AddSeconds(1));
        Assert.Equal([records[0].RecordId, records[1].RecordId], failed.Records.Select(r => r.Record.RecordId));
        Assert.Equal([records[0].RecordId, records[1].RecordId], retried.Records.Select(r => r.Record.RecordId));
        Assert.Equal(0, retried.Cursor);

        Assert.Equal(
            GovernanceExportReportResult.Applied,
            await audit.ReportGovernanceExportAsync("siem", "w1", retried.Records[^1].Sequence, T0.AddSeconds(1)));
        var next = await ClaimExportAsync(audit, "siem", T0.AddSeconds(2));
        Assert.Equal(retried.Records[^1].Sequence, next.Cursor);
        Assert.Equal(records[2].RecordId, Assert.Single(next.Records).Record.RecordId);

        Assert.Equal(
            GovernanceExportReportResult.Applied,
            await audit.ReportGovernanceExportAsync("siem", "w1", retried.Records[0].Sequence, T0.AddSeconds(2)));
        Assert.Equal(retried.Records[^1].Sequence, await ExportCursorAsync(audit, "siem"));

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(async () => await ClaimExportAsync(audit, "siem", T0.AddSeconds(3), maxRecords: 0));
        await audit.AppendGovernanceRecordsAsync([.. Enumerable.Range(0, store.Bounds.MaxMonitorPageSize + 1).Select(_ => AuditRecord())], T0);
        Assert.Equal(store.Bounds.MaxMonitorPageSize, (await ClaimExportAsync(audit, "archive", T0, maxRecords: int.MaxValue)).Records.Count);

        var longest = new string('x', store.Bounds.MaxGovernanceTextLength);
        await Assert.ThrowsAnyAsync<ArgumentException>(async () => await ClaimExportAsync(audit, longest + "y", T0));
        await Assert.ThrowsAnyAsync<ArgumentException>(async () => await ClaimExportAsync(audit, "", T0));
        await Assert.ThrowsAnyAsync<ArgumentException>(async () => await ClaimExportAsync(audit, "Zeta", T0, workerId: ""));
        await Assert.ThrowsAnyAsync<ArgumentException>(async () => await audit.ReportGovernanceExportAsync("siem", "", next.Records[^1].Sequence, T0));
        Assert.True((await ClaimExportAsync(audit, longest, T0)).Acquired);
        Assert.True((await ClaimExportAsync(audit, "Zeta", T0)).Acquired);
        Assert.Equal(["Zeta", "archive", "siem", longest], (await audit.ListGovernanceExportersAsync()).Select(e => e.ExporterId));
    }

    /// <summary>
    /// Certifies that the purge never deletes a record above the lowest exporter cursor, and that removing an
    /// exporter lets the purge pass it. Two exporters export one and two of four old records. A purge past every
    /// record deletes only the first. Removing the slower exporter lets the next purge delete the second, and
    /// removing the last exporter lets it delete the rest. A second removal finds nothing.
    /// </summary>
    [Fact]
    public async Task Clause_5_19_GovernanceAudit_ThePurge_StopsAtTheLowestExporterCursor_AndARemovedExporterStopsBlockingIt()
    {
        var store = await CreateStoreAsync();
        if (!ProvidesGovernanceAudit(store, out var audit))
        {
            return;
        }
        var records = new[] { AuditRecord(), AuditRecord(), AuditRecord(), AuditRecord() };
        await audit.AppendGovernanceRecordsAsync(records, T0);
        var fast = await ClaimExportAsync(audit, "siem", T0, maxRecords: 2);
        await audit.ReportGovernanceExportAsync("siem", "w1", fast.Records[^1].Sequence, T0);
        var slow = await ClaimExportAsync(audit, "archive", T0, maxRecords: 1);
        await audit.ReportGovernanceExportAsync("archive", "w1", slow.Records[^1].Sequence, T0);
        var cutoff = T0 + AuditWindow;

        async Task<IEnumerable<Guid>> RemainingAsync()
            => (await ListAllAsync(audit, new GovernanceRecordQuery())).Select(row => row.Record.RecordId);

        await PurgeAllAsync(audit, cutoff);
        Assert.Equal(records.Skip(1).Select(r => r.RecordId), await RemainingAsync());

        Assert.True(await audit.RemoveGovernanceExporterAsync("archive"));
        Assert.False(await audit.RemoveGovernanceExporterAsync("archive"));
        await PurgeAllAsync(audit, cutoff);
        Assert.Equal(records.Skip(2).Select(r => r.RecordId), await RemainingAsync());

        Assert.True(await audit.RemoveGovernanceExporterAsync("siem"));
        await PurgeAllAsync(audit, cutoff);
        Assert.Empty(await RemainingAsync());
        Assert.Empty(await audit.ListGovernanceExportersAsync());
    }
}
