namespace BackWave.Storage;

/// <summary>The export cursor's lease and purge floor, decided from an exporter's row alone.</summary>
internal static class GovernanceExportLease
{
    /// <summary>
    /// Whether <paramref name="workerId"/> may claim an exporter: one that is not registered, whose lease it
    /// holds, or whose lease is dead at <paramref name="now"/>. A lease is dead at its expiry instant.
    /// </summary>
    public static bool MayClaim(GovernanceExporterRow? exporter, string workerId, DateTimeOffset now)
        => exporter is null || exporter.LeaseOwner == workerId || exporter.LeaseExpiry <= now;

    /// <summary>What a report of <paramref name="workerId"/> on an exporter does at <paramref name="now"/>.</summary>
    public static GovernanceExportReportResult Report(GovernanceExporterRow? exporter, string workerId, DateTimeOffset now)
        => exporter is null ? GovernanceExportReportResult.UnknownExporter
            : exporter.LeaseOwner == workerId && exporter.LeaseExpiry > now ? GovernanceExportReportResult.Applied
            : GovernanceExportReportResult.FenceRejected;

    /// <summary>The highest sequence the purge may delete: the lowest exporter cursor, or every sequence with no exporter.</summary>
    public static long PurgeFloor(IEnumerable<GovernanceExporterRow> exporters)
        => exporters.Select(e => e.Cursor).DefaultIfEmpty(long.MaxValue).Min();
}
