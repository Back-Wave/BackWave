using System.Data;
using BackWave.Storage;
using Oracle.ManagedDataAccess.Client;
using Oracle.ManagedDataAccess.Types;

namespace BackWave.Oracle;

// The export of the governance audit and the purge of its records, which stops at the lowest exporter cursor.
public sealed partial class OracleJobStore
{
    /// <inheritdoc/>
    public async ValueTask<int> PurgeGovernanceRecordsAsync(DateTimeOffset cutoff, int maxRecords, CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxRecords, 1);
        await EnsureReadyAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await BeginAsync(connection, cancellationToken).ConfigureAwait(false);

        // The candidates, locked so a concurrent purge takes others. ROWNUM counts rows before ORDER BY sorts them,
        // so the oldest batch is capped in an inner query over the sorted rows, and the outer level locks it. A
        // record never changes, so the outer level repeats no predicate: whether a hold or an open run keeps it is
        // decided again by the delete.
        var window = new List<long>();
        var runs = new HashSet<Guid>();
        var approvals = new HashSet<Guid>();
        await using (var take = Cmd(
            $"""
             SELECT o.sequence, o.run_id, o.approval_id FROM backwave.agent_audit o
             WHERE o.sequence IN (
                 SELECT sequence FROM (
                     SELECT c.sequence FROM backwave.agent_audit c
                     WHERE c.recorded_at < :cutoff AND c.sequence <= {PurgeFloor}
                       AND NOT EXISTS ({KeptChain})
                     ORDER BY c.sequence
                 ) WHERE ROWNUM <= :batch)
             FOR UPDATE SKIP LOCKED
             """,
            connection, transaction))
        {
            take.Parameters.Add(Long("cutoff", cutoff.UtcTicks));
            take.Parameters.Add(Int("batch", Math.Min(maxRecords, options.Bounds.MaxPurgeBatch)));
            await using var reader = await take.ExecuteReaderCountedAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadCancellableAsync(cancellationToken).ConfigureAwait(false))
            {
                window.Add(reader.GetInt64(0));
                if (!reader.IsDBNull(1))
                {
                    runs.Add(ReadGuid(reader, 1));
                }
                if (!reader.IsDBNull(2))
                {
                    approvals.Add(ReadGuid(reader, 2));
                }
            }
        }
        if (window.Count == 0)
        {
            await transaction.RollbackAsync(cancellationToken).ConfigureAwait(false);
            return 0;
        }

        // The side rows first, in the order every writer takes them, approvals and then run attributes, so the
        // deletes below see a record that a writer holding one of them committed. Then the workflow rows of each
        // decision on a candidate's chain, as the sweep locks them: an append holds FOR UPDATE on its workflow row
        // until it commits, so SKIP LOCKED leaves a candidate whose run an append is filling for a later purge,
        // and a later append waits for this purge. Nothing waits while this holds a workflow row.
        await LockPurgeSideRowsAsync(connection, transaction, approvals, runs, cancellationToken).ConfigureAwait(false);
        var fences = await ReadPurgeFencesAsync(connection, transaction, window, cancellationToken).ConfigureAwait(false);
        var locked = await LockFenceWorkflowsAsync(
            connection, transaction, [.. fences.Select(f => f.WorkflowId).Distinct()], cancellationToken).ConfigureAwait(false);
        long[] fenced = [.. Fenced(window, fences, locked)];

        // Each statement reads a snapshot taken after the locks, so the keep rules and the floor see every append
        // and every exporter that committed before them. The side rows go when no record is left that names them.
        var purged = 0;
        foreach (var slice in fenced.Chunk(MaxInListIds))
        {
            await using var purge = Cmd(
                $"""
                 DELETE FROM backwave.agent_audit c
                 WHERE c.sequence IN ({ParameterList("s", slice.Length)}) AND c.sequence <= {PurgeFloor}
                   AND NOT EXISTS ({KeptChain})
                 """,
                connection, transaction);
            for (var i = 0; i < slice.Length; i++)
            {
                purge.Parameters.Add(Long($"s{i}", slice[i]));
            }
            purge.Parameters.Add(Long("cutoff", cutoff.UtcTicks));
            purged += await purge.ExecuteNonQueryCountedAsync(cancellationToken).ConfigureAwait(false);
        }
        foreach (var slice in approvals.Chunk(MaxInListIds))
        {
            await using var orphaned = Cmd(
                $"""
                 DELETE FROM backwave.agent_audit_approvals p
                 WHERE p.approval_id IN ({ParameterList("p", slice.Length)})
                   AND NOT EXISTS (SELECT 1 FROM backwave.agent_audit a WHERE a.approval_id = p.approval_id)
                 """,
                connection, transaction);
            AddIdList(orphaned, "p", slice);
            await orphaned.ExecuteNonQueryCountedAsync(cancellationToken).ConfigureAwait(false);
        }
        foreach (var slice in runs.Chunk(MaxInListIds))
        {
            await using var orphaned = Cmd(
                $"""
                 DELETE FROM backwave.agent_audit_run_attributes t
                 WHERE t.run_id IN ({ParameterList("r", slice.Length)})
                   AND NOT EXISTS (SELECT 1 FROM backwave.agent_audit a WHERE a.run_id = t.run_id)
                 """,
                connection, transaction);
            AddIdList(orphaned, "r", slice);
            await orphaned.ExecuteNonQueryCountedAsync(cancellationToken).ConfigureAwait(false);
        }
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return purged;
    }

    // The highest sequence the purge may delete: the lowest exporter cursor, or every sequence with no exporter.
    private const string PurgeFloor =
        "NVL((SELECT MIN(cursor_pos) FROM backwave.agent_audit_exporters), 9223372036854775807)";

    // A candidate c is kept when a record of its relatedId chain, walked up from c itself, is kept on its own:
    // a hold that keeps at the cutoff names it by its relatedId, its capability, or its run's audit attributes,
    // or it is an effect or signal decision of an open run. That is the downward fixed point of the hold rule,
    // decided per candidate. A run is open while a member is not Succeeded (3) or Cancelled (4). Its members are
    // the jobs of the workflows its $run index rows name, or, with none, the decision's execution and the jobs
    // of that job's workflow. A $run row carries the run id it names in run_id, so the run is found by id.
    private const string KeptChain =
        """
        SELECT 1 FROM backwave.agent_audit k
        WHERE EXISTS (
                  SELECT 1 FROM backwave.agent_audit_holds h
                  WHERE (h.released_at IS NULL OR h.released_at >= :cutoff)
                    AND (h.hold_id = k.related_id
                         OR (h.scope_kind = 1 AND NLSSORT(h.scope_key, 'NLS_SORT=BINARY') = NLSSORT(k.capability, 'NLS_SORT=BINARY'))
                         OR (h.scope_kind = 0 AND EXISTS (
                             SELECT 1 FROM backwave.agent_audit_run_attributes r
                             WHERE r.run_id = k.run_id AND NLSSORT(r.key, 'NLS_SORT=BINARY') = NLSSORT(h.scope_key, 'NLS_SORT=BINARY') AND NLSSORT(r.value, 'NLS_SORT=BINARY') = NLSSORT(h.scope_value, 'NLS_SORT=BINARY')))))
           OR (k.kind IN (1, 4) AND (
                  EXISTS (
                      SELECT 1 FROM backwave.agent_run_attributes x
                      JOIN backwave.jobs m ON m.workflow_id = x.workflow_id
                      WHERE x.run_id = k.run_id AND m.state NOT IN (3, 4))
                  OR (NOT EXISTS (SELECT 1 FROM backwave.agent_run_attributes x WHERE x.run_id = k.run_id)
                      AND EXISTS (
                          SELECT 1 FROM backwave.jobs e
                          WHERE e.job_id = k.execution_id
                            AND (e.state NOT IN (3, 4) OR EXISTS (
                                SELECT 1 FROM backwave.jobs m WHERE m.workflow_id = e.workflow_id AND m.state NOT IN (3, 4)))))))
        START WITH k.record_id = c.record_id
        CONNECT BY NOCYCLE k.record_id = PRIOR k.related_id
        """;

    private async ValueTask LockPurgeSideRowsAsync(
        OracleConnection connection, OracleTransaction transaction, IReadOnlyCollection<Guid> approvals, IReadOnlyCollection<Guid> runs,
        CancellationToken cancellationToken)
    {
        var attributes = await ReadAuditRunAttributesAsync(connection, transaction, runs, cancellationToken).ConfigureAwait(false);
        if (approvals.Count == 0 && attributes.Count == 0)
        {
            return;
        }
        Guid[] sortedApprovals = [.. approvals.Order()];
        attributes.Sort(AuditAttributeOrder);
        await using var command = Cmd(
            "DECLARE present NUMBER; BEGIN\n"
            + (sortedApprovals.Length == 0 ? "" : LockApprovalsLoop)
            + (attributes.Count == 0 ? "" : LockAuditAttributesLoop)
            + "END;",
            connection, transaction);
        if (sortedApprovals.Length > 0)
        {
            command.Parameters.Add(Int("approvalCount", sortedApprovals.Length));
            command.Parameters.Add(RawTable("approvals", sortedApprovals));
        }
        if (attributes.Count > 0)
        {
            AddAuditAttributeTables(command, attributes);
        }
        await command.ExecuteNonQueryCountedAsync(cancellationToken).ConfigureAwait(false);
    }

    // A row that a writer deleted meanwhile is gone, which is what the lock would have waited for.
    private const string LockApprovalsLoop =
        """
        FOR i IN 1 .. :approvalCount LOOP
            BEGIN
                SELECT 1 INTO present FROM backwave.agent_audit_approvals WHERE approval_id = :approvals(i) FOR UPDATE;
            EXCEPTION
                WHEN NO_DATA_FOUND THEN
                    NULL;
            END;
        END LOOP;

        """;

    private const string LockAuditAttributesLoop =
        """
        FOR i IN 1 .. :count LOOP
            BEGIN
                SELECT 1 INTO present FROM backwave.agent_audit_run_attributes
                WHERE run_id = :runIds(i) AND NLSSORT(key, 'NLS_SORT=BINARY') = NLSSORT(:keys(i), 'NLS_SORT=BINARY') AND NLSSORT(value, 'NLS_SORT=BINARY') = NLSSORT(:vals(i), 'NLS_SORT=BINARY')
                FOR UPDATE;
            EXCEPTION
                WHEN NO_DATA_FOUND THEN
                    NULL;
            END;
        END LOOP;

        """;

    // The workflows each candidate's chain fences: those of its decisions' runs, or with no run index row, of
    // their executions.
    private async ValueTask<List<(long Root, Guid WorkflowId)>> ReadPurgeFencesAsync(
        OracleConnection connection, OracleTransaction transaction, IReadOnlyList<long> window, CancellationToken cancellationToken)
    {
        var fences = new List<(long Root, Guid WorkflowId)>();
        foreach (var slice in window.Chunk(MaxInListIds))
        {
            await using var read = Cmd(
                $"""
                 WITH chain AS (
                     SELECT CONNECT_BY_ROOT k.sequence AS root, k.kind, k.run_id, k.execution_id
                     FROM backwave.agent_audit k
                     START WITH k.sequence IN ({ParameterList("s", slice.Length)})
                     CONNECT BY NOCYCLE k.record_id = PRIOR k.related_id
                 )
                 SELECT chain.root, x.workflow_id FROM chain
                 JOIN backwave.agent_run_attributes x ON x.run_id = chain.run_id
                 WHERE chain.kind IN (1, 4)
                 UNION
                 SELECT chain.root, e.workflow_id FROM chain
                 JOIN backwave.jobs e ON e.job_id = chain.execution_id
                 WHERE chain.kind IN (1, 4) AND e.workflow_id IS NOT NULL
                 """,
                connection, transaction);
            for (var i = 0; i < slice.Length; i++)
            {
                read.Parameters.Add(Long($"s{i}", slice[i]));
            }
            await using var reader = await read.ExecuteReaderCountedAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadCancellableAsync(cancellationToken).ConfigureAwait(false))
            {
                fences.Add((reader.GetInt64(0), ReadGuid(reader, 1)));
            }
        }
        return fences;
    }

    // SKIP LOCKED never waits, so the order of these locks does not matter.
    private async ValueTask<HashSet<Guid>> LockFenceWorkflowsAsync(
        OracleConnection connection, OracleTransaction transaction, IReadOnlyList<Guid> workflows, CancellationToken cancellationToken)
    {
        var locked = new HashSet<Guid>();
        foreach (var slice in workflows.Chunk(MaxInListIds))
        {
            await using var lockRows = Cmd(
                $"SELECT workflow_id FROM backwave.workflows WHERE workflow_id IN ({ParameterList("w", slice.Length)}) FOR UPDATE SKIP LOCKED",
                connection, transaction);
            AddIdList(lockRows, "w", slice);
            await using var reader = await lockRows.ExecuteReaderCountedAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadCancellableAsync(cancellationToken).ConfigureAwait(false))
            {
                locked.Add(ReadGuid(reader, 0));
            }
        }
        return locked;
    }

    // The candidates whose every fence workflow this purge holds. One that another transaction holds, or that is
    // gone, leaves its candidate for a later purge.
    private static IEnumerable<long> Fenced(IReadOnlyList<long> window, IReadOnlyList<(long Root, Guid WorkflowId)> fences, IReadOnlySet<Guid> locked)
    {
        var open = fences.Where(f => !locked.Contains(f.WorkflowId)).Select(f => f.Root).ToHashSet();
        return window.Where(root => !open.Contains(root));
    }

    /// <inheritdoc/>
    public async ValueTask<GovernanceExportClaim> ClaimGovernanceExportAsync(
        GovernanceExportClaimRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        RequireExporterId(request.ExporterId);
        ArgumentException.ThrowIfNullOrEmpty(request.WorkerId, nameof(request));
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(request.Lease, TimeSpan.Zero, nameof(request));
        var batch = ClampPage(request.MaxRecords, nameof(request));
        await EnsureReadyAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await BeginAsync(connection, cancellationToken).ConfigureAwait(false);

        // The block registers the exporter or locks its row, so one worker at a time claims and the cursor read
        // is the committed one.
        var cursor = OutLong("cursorPos");
        var owner = new OracleParameter("owner", OracleDbType.Varchar2, 450) { Direction = ParameterDirection.Output };
        var expiry = OutLong("expiry");
        var registered = OutLong("registered");
        await using (var take = Cmd(
            $"""
            BEGIN
                FOR try_no IN 1 .. {InsertOrLockTries} LOOP
                    BEGIN
                        SELECT cursor_pos, lease_owner, lease_expiry INTO :cursorPos, :owner, :expiry
                        FROM backwave.agent_audit_exporters WHERE NLSSORT(exporter_id, 'NLS_SORT=BINARY') = NLSSORT(:exporterId, 'NLS_SORT=BINARY')
                        FOR UPDATE;
                        :registered := 0;
                        EXIT;
                    EXCEPTION
                        WHEN NO_DATA_FOUND THEN
                            BEGIN
                                INSERT INTO backwave.agent_audit_exporters (exporter_id, cursor_pos, lease_owner, lease_expiry)
                                VALUES (:exporterId, 0, :workerId, :leaseExpiry);
                                :cursorPos := 0;
                                :registered := 1;
                                EXIT;
                            EXCEPTION
                                WHEN DUP_VAL_ON_INDEX THEN
                                    IF try_no = {InsertOrLockTries} THEN {InsertOrLockExhausted} END IF;
                            END;
                    END;
                END LOOP;
            END;
            """,
            connection, transaction))
        {
            take.Parameters.Add(Str("exporterId", request.ExporterId));
            take.Parameters.Add(Str("workerId", request.WorkerId));
            take.Parameters.Add(Long("leaseExpiry", (request.Now + request.Lease).UtcTicks));
            take.Parameters.AddRange(new[] { cursor, owner, expiry, registered });
            await take.ExecuteNonQueryCountedAsync(cancellationToken).ConfigureAwait(false);
        }
        if (((OracleDecimal)registered.Value).ToInt64() == 0)
        {
            var exporter = new GovernanceExporterRow(
                request.ExporterId, ((OracleDecimal)cursor.Value).ToInt64(), owner.Value.ToString()!,
                Instant(((OracleDecimal)expiry.Value).ToInt64()));
            if (!GovernanceExportLease.MayClaim(exporter, request.WorkerId, request.Now))
            {
                await transaction.RollbackAsync(cancellationToken).ConfigureAwait(false);
                return new GovernanceExportClaim(false, exporter.Cursor, []);
            }
            await using var renew = Cmd(
                "UPDATE backwave.agent_audit_exporters SET lease_owner = :workerId, lease_expiry = :leaseExpiry WHERE NLSSORT(exporter_id, 'NLS_SORT=BINARY') = NLSSORT(:exporterId, 'NLS_SORT=BINARY')",
                connection, transaction);
            renew.Parameters.Add(Str("workerId", request.WorkerId));
            renew.Parameters.Add(Long("leaseExpiry", (request.Now + request.Lease).UtcTicks));
            renew.Parameters.Add(Str("exporterId", request.ExporterId));
            await renew.ExecuteNonQueryCountedAsync(cancellationToken).ConfigureAwait(false);
        }
        var claimedFrom = ((OracleDecimal)cursor.Value).ToInt64();

        IReadOnlyList<GovernanceRecordRow> records = [];
        if (await AdvanceCommitHorizonAsync(connection, transaction, AuditHorizon, cancellationToken).ConfigureAwait(false)
            is { } horizon)
        {
            await using var scan = Cmd(
                $"""
                 SELECT {RecordColumns} FROM backwave.agent_audit a
                 WHERE a.sequence > :cursorPos AND a.sequence <= :horizon
                 ORDER BY a.sequence
                 FETCH FIRST :limit ROWS ONLY
                 """,
                connection, transaction);
            scan.Parameters.Add(Long("cursorPos", claimedFrom));
            scan.Parameters.Add(Long("horizon", horizon));
            scan.Parameters.Add(Int("limit", batch));
            records = await ReadRecordRowsAsync(connection, transaction, scan, cancellationToken).ConfigureAwait(false);
        }
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return new GovernanceExportClaim(true, claimedFrom, records);
    }

    /// <inheritdoc/>
    public async ValueTask<GovernanceExportReportResult> ReportGovernanceExportAsync(
        string exporterId, string workerId, long exportedThrough, DateTimeOffset now, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(exporterId);
        ArgumentException.ThrowIfNullOrEmpty(workerId);
        await EnsureReadyAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await BeginAsync(connection, cancellationToken).ConfigureAwait(false);
        GovernanceExporterRow? exporter = null;
        await using (var read = Cmd(
            $"SELECT {ExporterColumns} FROM backwave.agent_audit_exporters WHERE NLSSORT(exporter_id, 'NLS_SORT=BINARY') = NLSSORT(:exporterId, 'NLS_SORT=BINARY') FOR UPDATE",
            connection, transaction))
        {
            read.Parameters.Add(Str("exporterId", exporterId));
            await using var reader = await read.ExecuteReaderCountedAsync(cancellationToken).ConfigureAwait(false);
            if (await reader.ReadCancellableAsync(cancellationToken).ConfigureAwait(false))
            {
                exporter = ReadExporter(reader);
            }
        }
        var result = GovernanceExportLease.Report(exporter, workerId, now);
        if (result == GovernanceExportReportResult.Applied && exportedThrough > exporter!.Cursor)
        {
            await using var move = Cmd(
                "UPDATE backwave.agent_audit_exporters SET cursor_pos = :cursorPos WHERE NLSSORT(exporter_id, 'NLS_SORT=BINARY') = NLSSORT(:exporterId, 'NLS_SORT=BINARY')", connection, transaction);
            move.Parameters.Add(Long("cursorPos", exportedThrough));
            move.Parameters.Add(Str("exporterId", exporterId));
            await move.ExecuteNonQueryCountedAsync(cancellationToken).ConfigureAwait(false);
        }
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return result;
    }

    /// <inheritdoc/>
    public async ValueTask<IReadOnlyList<GovernanceExporterRow>> ListGovernanceExportersAsync(CancellationToken cancellationToken = default)
    {
        await EnsureReadyAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = Cmd($"SELECT {ExporterColumns} FROM backwave.agent_audit_exporters", connection);
        var exporters = new List<GovernanceExporterRow>();
        await using var reader = await command.ExecuteReaderCountedAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadCancellableAsync(cancellationToken).ConfigureAwait(false))
        {
            exporters.Add(ReadExporter(reader));
        }
        // Sorted here, not by the database: an ordinal sort compares UTF-16 code units, which no collation does.
        exporters.Sort(static (a, b) => string.CompareOrdinal(a.ExporterId, b.ExporterId));
        return exporters;
    }

    /// <inheritdoc/>
    public async ValueTask<bool> RemoveGovernanceExporterAsync(string exporterId, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(exporterId);
        await EnsureReadyAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = Cmd("DELETE FROM backwave.agent_audit_exporters WHERE NLSSORT(exporter_id, 'NLS_SORT=BINARY') = NLSSORT(:exporterId, 'NLS_SORT=BINARY')", connection);
        command.Parameters.Add(Str("exporterId", exporterId));
        return await command.ExecuteNonQueryCountedAsync(cancellationToken).ConfigureAwait(false) == 1;
    }

    private static GovernanceExporterRow ReadExporter(OracleDataReader reader)
        => new(reader.GetString(0), reader.GetInt64(1), reader.GetString(2), Instant(reader.GetInt64(3)));
}
