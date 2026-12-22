using System.Data;
using System.Text.Json;
using BackWave.Storage;
using Microsoft.Data.SqlClient;

namespace BackWave.SqlServer;

// The export of the governance audit and the purge of its records, which stops at the lowest exporter cursor.
public sealed partial class SqlServerJobStore
{
    private const string ExporterColumns = "exporter_id, cursor_pos, lease_owner, lease_expiry";

    // The highest sequence the purge may delete: the lowest exporter cursor, or every sequence with no exporter.
    private const string PurgeFloor =
        "COALESCE((SELECT MIN(cursor_pos) FROM backwave.agent_audit_exporters), 9223372036854775807)";

    /// <inheritdoc/>
    public async ValueTask<int> PurgeGovernanceRecordsAsync(DateTimeOffset cutoff, int maxRecords, CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxRecords, 1);
        await EnsureReadyAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);

        var (window, runs, approvals) = await TakePurgeCandidatesAsync(
            connection, transaction, cutoff, Math.Min(maxRecords, options.Bounds.MaxPurgeBatch), cancellationToken).ConfigureAwait(false);
        if (window.Count == 0)
        {
            await transaction.RollbackAsync(cancellationToken).ConfigureAwait(false);
            return 0;
        }

        // The side rows first, in the order every writer takes them, approvals and then run attributes, so the
        // deletes below see a record that a writer holding one of them committed. A DELETE that waited for such a
        // row itself would not: it reads the trail at the snapshot of its first read, which can come before the
        // wait. Then the workflow rows of each
        // decision on a candidate's chain: an append holds a shared lock on its workflow row until it commits, so
        // READPAST leaves a candidate whose run an append is filling for a later purge, and a later append waits
        // for this purge. Nothing waits while this holds a workflow row.
        Guid[] sortedApprovals = [.. approvals.Order()];
        var attributes = await ReadAuditRunAttributesAsync(connection, transaction, runs, cancellationToken).ConfigureAwait(false);
        await LockPurgeSideRowsAsync(connection, transaction, sortedApprovals, attributes, cancellationToken).ConfigureAwait(false);
        await FailpointAsync("governance-purge", cancellationToken).ConfigureAwait(false);
        var fences = await ReadPurgeFencesAsync(connection, transaction, window, cancellationToken).ConfigureAwait(false);
        var locked = await LockFenceWorkflowsAsync(
            connection, transaction, [.. fences.Select(f => f.WorkflowId).Distinct()], cancellationToken).ConfigureAwait(false);
        long[] fenced = [.. Fenced(window, fences, locked)];
        if (fenced.Length == 0)
        {
            await transaction.RollbackAsync(cancellationToken).ConfigureAwait(false);
            return 0;
        }

        // Each statement reads a snapshot taken after the locks, so the keep rules and the floor see every append
        // and every exporter that committed before them. The floor is read into a variable first, so the record
        // DELETE seeks the rows this purge holds: with the floor inside it, the DELETE scans the trail under update
        // locks, and waits for the open record of an append that waits for a side row this purge holds. The side rows
        // go when no record is left that names them.
        int purged;
        await using (var purge = Cmd(
            $"""
             DECLARE @fenced TABLE ([sequence] bigint PRIMARY KEY);
             DECLARE @purged int, @floor bigint = {PurgeFloor};
             INSERT INTO @fenced ([sequence]) SELECT CAST([value] AS bigint) FROM OPENJSON(@sequences);
             {RelatedChain("@fenced")}
             DELETE a FROM @fenced f INNER LOOP JOIN backwave.agent_audit a ON a.[sequence] = f.[sequence]
             WHERE a.[sequence] <= @floor AND NOT EXISTS (SELECT 1 FROM chain k WHERE k.root = f.[sequence] AND ({KeptOnItsOwn}))
             OPTION (MAXRECURSION 0);
             SET @purged = @@ROWCOUNT;
             DELETE p FROM OPENJSON(@approvals) WITH (id uniqueidentifier '$') i
             INNER LOOP JOIN backwave.agent_audit_approvals p ON p.approval_id = i.id
             WHERE NOT EXISTS (SELECT 1 FROM backwave.agent_audit a WHERE a.approval_id = p.approval_id);
             {DeclareAuditAttributeRows}
             DELETE t FROM @rows r
             INNER LOOP JOIN backwave.agent_audit_run_attributes t ON t.run_id = r.run_id AND t.[key] = r.[key] AND t.[value] = r.[value]
             WHERE NOT EXISTS (SELECT 1 FROM backwave.agent_audit a WHERE a.run_id = t.run_id);
             SELECT @purged;
             """,
            connection, transaction))
        {
            purge.Parameters.Add("sequences", SqlDbType.NVarChar, -1).Value = JsonSerializer.Serialize(fenced);
            purge.Parameters.Add("cutoff", SqlDbType.BigInt).Value = cutoff.UtcTicks;
            purge.Parameters.Add("approvals", SqlDbType.NVarChar, -1).Value = JsonSerializer.Serialize(sortedApprovals);
            purge.Parameters.Add("attributes", SqlDbType.NVarChar, -1).Value = AuditAttributesJson(attributes);
            purged = (int)(await purge.ExecuteScalarCountedAsync(cancellationToken).ConfigureAwait(false))!;
        }
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return purged;
    }

    // The oldest records that no hold or open run keeps, up to `batch`, locked so a concurrent purge takes others.
    // The candidates are read a window at a time, so the records a hold keeps at the start of the trail never end a
    // batch short. A record never changes, so whether a hold or an open run keeps it is decided again by the delete.
    private async ValueTask<(List<long> Window, HashSet<Guid> Runs, HashSet<Guid> Approvals)> TakePurgeCandidatesAsync(
        SqlConnection connection, SqlTransaction transaction, DateTimeOffset cutoff, int batch, CancellationToken cancellationToken)
    {
        await using var take = Cmd(
            $"""
             DECLARE @window TABLE ([sequence] bigint PRIMARY KEY);
             DECLARE @kept TABLE (root bigint PRIMARY KEY);
             DECLARE @taken TABLE ([sequence] bigint PRIMARY KEY, run_id uniqueidentifier NULL, approval_id uniqueidentifier NULL);
             DECLARE @floor bigint = {PurgeFloor}, @after bigint = 0, @read int, @need int = @batch;
             WHILE @need > 0
             BEGIN
                 DELETE FROM @window;
                 DELETE FROM @kept;
                 INSERT INTO @window ([sequence])
                 SELECT TOP (@batch) [sequence] FROM backwave.agent_audit
                 WHERE [sequence] > @after AND [sequence] <= @floor AND recorded_at < @cutoff
                 ORDER BY [sequence];
                 SET @read = @@ROWCOUNT;
                 IF @read = 0 BREAK;
                 {RelatedChain("@window")}
                 INSERT INTO @kept (root) SELECT DISTINCT k.root FROM chain k WHERE {KeptOnItsOwn}
                 OPTION (MAXRECURSION 0);
                 INSERT INTO @taken ([sequence], run_id, approval_id)
                 SELECT TOP (@need) a.[sequence], a.run_id, a.approval_id
                 FROM @window w INNER LOOP JOIN backwave.agent_audit a WITH (UPDLOCK, ROWLOCK, READPAST) ON a.[sequence] = w.[sequence]
                 WHERE NOT EXISTS (SELECT 1 FROM @kept x WHERE x.root = w.[sequence])
                 ORDER BY w.[sequence];
                 SET @need -= @@ROWCOUNT;
                 IF @read < @batch BREAK;
                 SELECT @after = MAX([sequence]) FROM @window;
             END;
             SELECT [sequence], run_id, approval_id FROM @taken ORDER BY [sequence];
             """,
            connection, transaction);
        take.Parameters.Add("cutoff", SqlDbType.BigInt).Value = cutoff.UtcTicks;
        take.Parameters.Add("batch", SqlDbType.Int).Value = batch;
        var window = new List<long>();
        var runs = new HashSet<Guid>();
        var approvals = new HashSet<Guid>();
        await using var reader = await take.ExecuteReaderCountedAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadCancellableAsync(cancellationToken).ConfigureAwait(false))
        {
            window.Add(reader.GetInt64(0));
            if (!reader.IsDBNull(1))
            {
                runs.Add(reader.GetGuid(1));
            }
            if (!reader.IsDBNull(2))
            {
                approvals.Add(reader.GetGuid(2));
            }
        }
        return (window, runs, approvals);
    }

    // A statement prefix that defines `chain`: each record of `roots`, a table variable with a [sequence] column,
    // and every record up its relatedId chain, with the root it was walked from. A CTE cannot sit inside a
    // subquery, so the walk is the statement's own CTE. It stops at a record the walk from that root met before,
    // and a chain can be longer than the default recursion limit of 100, so the statement ends with
    // OPTION (MAXRECURSION 0).
    private static string RelatedChain(string roots) =>
        $"""
        WITH chain (root, record_id, related_id, kind, run_id, execution_id, capability, walked) AS (
            SELECT a.[sequence], a.record_id, a.related_id, a.kind, a.run_id, a.execution_id, a.capability,
                   CAST(CONVERT(nchar(36), a.record_id) AS nvarchar(max))
            FROM {roots} s JOIN backwave.agent_audit a ON a.[sequence] = s.[sequence]
            UNION ALL
            SELECT chain.root, k.record_id, k.related_id, k.kind, k.run_id, k.execution_id, k.capability,
                   chain.walked + CONVERT(nchar(36), k.record_id)
            FROM chain JOIN backwave.agent_audit k ON k.record_id = chain.related_id
            WHERE CHARINDEX(CONVERT(nchar(36), k.record_id), chain.walked) = 0)
        """;

    // Whether chain record k is kept on its own: a hold that keeps at the cutoff names it by its relatedId, its
    // capability, or its run's audit attributes, or it is an effect or signal decision of an open run. A candidate is
    // kept when a record of its chain is, which is the downward fixed point of the hold rule, decided per candidate.
    // A run is open while a member is not Succeeded (3) or Cancelled (4). Its members are the jobs of the workflows
    // its $run index rows name, or, with none, the decision's execution and the jobs of that job's workflow. A $run
    // row carries the run id it names in run_id, so the run is found by id.
    private static readonly string KeptOnItsOwn =
        $"""
        EXISTS (
            SELECT 1 FROM backwave.agent_audit_holds h
            WHERE (h.released_at IS NULL OR h.released_at >= @cutoff)
              AND (h.hold_id = k.related_id
                   OR (h.scope_kind = 1 AND {SameText("h.scope_key", "k.capability")})
                   OR (h.scope_kind = 0 AND EXISTS (
                       SELECT 1 FROM backwave.agent_audit_run_attributes r
                       WHERE r.run_id = k.run_id AND {SameText("r.[key]", "h.scope_key")} AND {SameText("r.[value]", "h.scope_value")}))))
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
        """;

    // Locks each approval row and then each audit attribute row, one statement a row, in the order the writers lock
    // them. A row that a writer deleted meanwhile is gone, which is what the lock would have waited for.
    private async ValueTask LockPurgeSideRowsAsync(
        SqlConnection connection, SqlTransaction transaction, IReadOnlyList<Guid> sortedApprovals,
        IReadOnlyList<(Guid RunId, string Key, string Value)> sortedAttributes, CancellationToken cancellationToken)
    {
        if (sortedApprovals.Count == 0 && sortedAttributes.Count == 0)
        {
            return;
        }
        await using var command = Cmd(
            $"""
             DECLARE @approvalRows TABLE (ordinal int PRIMARY KEY, approval_id uniqueidentifier NOT NULL);
             INSERT INTO @approvalRows (ordinal, approval_id)
             SELECT CAST([key] AS int), CAST([value] AS uniqueidentifier) FROM OPENJSON(@approvals);
             {DeclareAuditAttributeRows}
             DECLARE @approval uniqueidentifier, @approvalCount int = (SELECT COUNT(*) FROM @approvalRows);
             WHILE @i < @approvalCount
             BEGIN
                 SELECT @approval = approval_id FROM @approvalRows WHERE ordinal = @i;
                 SELECT @present = 1 FROM backwave.agent_audit_approvals WITH (UPDLOCK, ROWLOCK) WHERE approval_id = @approval;
                 SET @i += 1;
             END;
             SET @i = 0;
             WHILE @i < @n
             BEGIN
                 SELECT @run = run_id, @k = [key], @v = [value] FROM @rows WHERE ordinal = @i;
                 SELECT @present = 1 FROM backwave.agent_audit_run_attributes WITH (UPDLOCK, ROWLOCK)
                 WHERE run_id = @run AND {SameText("[key]", "@k")} AND {SameText("[value]", "@v")};
                 SET @i += 1;
             END;
             """,
            connection, transaction);
        command.Parameters.Add("approvals", SqlDbType.NVarChar, -1).Value = JsonSerializer.Serialize(sortedApprovals);
        command.Parameters.Add("attributes", SqlDbType.NVarChar, -1).Value = AuditAttributesJson(sortedAttributes);
        await command.ExecuteNonQueryCountedAsync(cancellationToken).ConfigureAwait(false);
    }

    // The workflows each candidate's chain fences: those of its decisions' runs, or with no run index row, of
    // their executions.
    private async ValueTask<List<(long Root, Guid WorkflowId)>> ReadPurgeFencesAsync(
        SqlConnection connection, SqlTransaction transaction, IReadOnlyList<long> window, CancellationToken cancellationToken)
    {
        await using var read = Cmd(
            $"""
             DECLARE @roots TABLE ([sequence] bigint PRIMARY KEY);
             INSERT INTO @roots ([sequence]) SELECT CAST([value] AS bigint) FROM OPENJSON(@sequences);
             {RelatedChain("@roots")}
             SELECT k.root, x.workflow_id FROM chain k
             JOIN backwave.agent_run_attributes x ON x.run_id = k.run_id
             WHERE k.kind IN (1, 4)
             UNION
             SELECT k.root, e.workflow_id FROM chain k
             JOIN backwave.jobs e ON e.job_id = k.execution_id
             WHERE k.kind IN (1, 4) AND e.workflow_id IS NOT NULL
             OPTION (MAXRECURSION 0);
             """,
            connection, transaction);
        read.Parameters.Add("sequences", SqlDbType.NVarChar, -1).Value = JsonSerializer.Serialize(window);
        var fences = new List<(long Root, Guid WorkflowId)>();
        await using var reader = await read.ExecuteReaderCountedAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadCancellableAsync(cancellationToken).ConfigureAwait(false))
        {
            fences.Add((reader.GetInt64(0), reader.GetGuid(1)));
        }
        return fences;
    }

    // READPAST never waits, so the order of these locks does not matter. XLOCK skips a row that an append holds
    // under its shared lock, which UPDLOCK would not.
    private async ValueTask<HashSet<Guid>> LockFenceWorkflowsAsync(
        SqlConnection connection, SqlTransaction transaction, IReadOnlyList<Guid> workflows, CancellationToken cancellationToken)
    {
        var locked = new HashSet<Guid>();
        if (workflows.Count == 0)
        {
            return locked;
        }
        await using var lockRows = Cmd(
            """
            SELECT w.workflow_id FROM OPENJSON(@workflows) WITH (id uniqueidentifier '$') i
            INNER LOOP JOIN backwave.workflows w WITH (XLOCK, ROWLOCK, READPAST) ON w.workflow_id = i.id
            """,
            connection, transaction);
        lockRows.Parameters.Add("workflows", SqlDbType.NVarChar, -1).Value = JsonSerializer.Serialize(workflows);
        await using var reader = await lockRows.ExecuteReaderCountedAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadCancellableAsync(cancellationToken).ConfigureAwait(false))
        {
            locked.Add(reader.GetGuid(0));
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
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);

        // The batch registers the exporter or locks its row, so one worker at a time claims and the cursor read is
        // the committed one. The worker id is bound unsized, so one longer than lease_owner fails the write instead
        // of being cut short.
        GovernanceExporterRow? exporter = null;
        long claimedFrom;
        await using (var take = Cmd(
            $"""
             DECLARE @cursor bigint, @owner nvarchar(450), @expiry bigint, @registered int = 0, @try int = 1;
             WHILE 1 = 1
             BEGIN
                 SELECT @cursor = cursor_pos, @owner = lease_owner, @expiry = lease_expiry
                 FROM backwave.agent_audit_exporters WITH (UPDLOCK, ROWLOCK) WHERE {SameText("exporter_id", "@exporterId")};
                 IF @@ROWCOUNT = 1 BREAK;
                 BEGIN TRY
                     INSERT INTO backwave.agent_audit_exporters (exporter_id, cursor_pos, lease_owner, lease_expiry)
                     VALUES (@exporterId, 0, @workerId, @leaseExpiry);
                     SELECT @cursor = 0, @registered = 1;
                     BREAK;
                 END TRY
                 BEGIN CATCH
                     IF ERROR_NUMBER() NOT IN (2627, 2601) THROW;
                 END CATCH;
                 IF @try = {InsertOrLockTries} {InsertOrLockExhausted}
                 SET @try += 1;
             END;
             SELECT @cursor, @owner, @expiry, @registered;
             """,
            connection, transaction))
        {
            take.Parameters.Add("exporterId", SqlDbType.NVarChar, GovernanceTextColumnLength).Value = request.ExporterId;
            take.Parameters.Add("workerId", SqlDbType.NVarChar, -1).Value = request.WorkerId;
            take.Parameters.Add("leaseExpiry", SqlDbType.BigInt).Value = (request.Now + request.Lease).UtcTicks;
            try
            {
                await using var reader = await take.ExecuteReaderCountedAsync(cancellationToken).ConfigureAwait(false);
                await reader.ReadCancellableAsync(cancellationToken).ConfigureAwait(false);
                claimedFrom = reader.GetInt64(0);
                if (reader.GetInt32(3) == 0)
                {
                    exporter = new GovernanceExporterRow(request.ExporterId, claimedFrom, reader.GetString(1), Instant(reader.GetInt64(2)));
                }
            }
            catch (SqlException exception) when (exception.Number == InsertOrLockExhaustedNumber)
            {
                throw InsertOrLockGaveUp(exception);
            }
        }
        if (exporter is not null)
        {
            if (!GovernanceExportLease.MayClaim(exporter, request.WorkerId, request.Now))
            {
                await transaction.RollbackAsync(cancellationToken).ConfigureAwait(false);
                return new GovernanceExportClaim(false, exporter.Cursor, []);
            }
            await using var renew = Cmd(
                $"UPDATE backwave.agent_audit_exporters SET lease_owner = @workerId, lease_expiry = @leaseExpiry WHERE {SameText("exporter_id", "@exporterId")}",
                connection, transaction);
            renew.Parameters.Add("workerId", SqlDbType.NVarChar, -1).Value = request.WorkerId;
            renew.Parameters.Add("leaseExpiry", SqlDbType.BigInt).Value = (request.Now + request.Lease).UtcTicks;
            renew.Parameters.Add("exporterId", SqlDbType.NVarChar, GovernanceTextColumnLength).Value = request.ExporterId;
            await renew.ExecuteNonQueryCountedAsync(cancellationToken).ConfigureAwait(false);
        }

        IReadOnlyList<GovernanceRecordRow> records = [];
        if (await AdvanceCommitHorizonAsync(connection, transaction, AuditHorizon, cancellationToken).ConfigureAwait(false)
            is { } horizon)
        {
            await using var scan = Cmd(
                $"""
                 SELECT TOP (@limit) {RecordColumns} FROM backwave.agent_audit a
                 WHERE a.[sequence] > @cursorPos AND a.[sequence] <= @horizon
                 ORDER BY a.[sequence]
                 """,
                connection, transaction);
            scan.Parameters.Add("cursorPos", SqlDbType.BigInt).Value = claimedFrom;
            scan.Parameters.Add("horizon", SqlDbType.BigInt).Value = horizon;
            scan.Parameters.Add("limit", SqlDbType.Int).Value = batch;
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
        // No exporter has a longer id, and the sized parameter below would cut one down to a row's.
        if (exporterId.Length > GovernanceTextColumnLength)
        {
            return GovernanceExportReportResult.UnknownExporter;
        }
        await EnsureReadyAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        GovernanceExporterRow? exporter = null;
        await using (var read = Cmd(
            $"SELECT {ExporterColumns} FROM backwave.agent_audit_exporters WITH (UPDLOCK, ROWLOCK) WHERE {SameText("exporter_id", "@exporterId")}",
            connection, transaction))
        {
            read.Parameters.Add("exporterId", SqlDbType.NVarChar, GovernanceTextColumnLength).Value = exporterId;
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
                $"UPDATE backwave.agent_audit_exporters SET cursor_pos = @cursorPos WHERE {SameText("exporter_id", "@exporterId")}", connection, transaction);
            move.Parameters.Add("cursorPos", SqlDbType.BigInt).Value = exportedThrough;
            move.Parameters.Add("exporterId", SqlDbType.NVarChar, GovernanceTextColumnLength).Value = exporterId;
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
        // Sorted here, not by the database, so the order is the ordinal one whatever the collation does.
        exporters.Sort(static (a, b) => string.CompareOrdinal(a.ExporterId, b.ExporterId));
        return exporters;
    }

    /// <inheritdoc/>
    public async ValueTask<bool> RemoveGovernanceExporterAsync(string exporterId, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(exporterId);
        // No exporter has a longer id, and the sized parameter below would cut one down to a row's.
        if (exporterId.Length > GovernanceTextColumnLength)
        {
            return false;
        }
        await EnsureReadyAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = Cmd($"DELETE FROM backwave.agent_audit_exporters WHERE {SameText("exporter_id", "@exporterId")}", connection);
        command.Parameters.Add("exporterId", SqlDbType.NVarChar, GovernanceTextColumnLength).Value = exporterId;
        return await command.ExecuteNonQueryCountedAsync(cancellationToken).ConfigureAwait(false) == 1;
    }

    private static GovernanceExporterRow ReadExporter(SqlDataReader reader)
        => new(reader.GetString(0), reader.GetInt64(1), reader.GetString(2), Instant(reader.GetInt64(3)));
}
