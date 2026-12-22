namespace BackWave.Torture.Tests;

public sealed class UpgradeTableAuditTests
{
    private static Dictionary<string, long> Tables(params (string Table, long Rows)[] tables)
        => tables.ToDictionary(t => t.Table, t => t.Rows, StringComparer.Ordinal);

    private static readonly Dictionary<string, long> Populated = Tables(("jobs", 5), ("workflows", 2));
    private static readonly Dictionary<string, long> FreshInstall = Tables(("jobs", 0), ("workflows", 0), ("agent_control_epoch", 1));

    private static IReadOnlyList<string> Check(
        Dictionary<string, long> migrated, Dictionary<string, long>? populated = null, Dictionary<string, long>? freshInstall = null)
        => [.. UpgradeTableAudit.Check(7, populated ?? Populated, migrated, freshInstall ?? FreshInstall).Select(v => v.Message)];

    [Fact]
    public void AMigrationThatKeepsEveryRowAndSeedsTheNewTables_IsClean()
        => Assert.Empty(Check(Tables(("jobs", 5), ("workflows", 2), ("agent_control_epoch", 1))));

    [Fact]
    public void AMigrationThatLosesARow_IsReported()
        => Assert.Equal(
            ["backwave.jobs held 5 row(s) at v7 and 4 after the migration."],
            Check(Tables(("jobs", 4), ("workflows", 2), ("agent_control_epoch", 1))));

    [Fact]
    public void AMigrationThatDropsATable_IsReported()
        => Assert.Equal(
            ["The migration from v7 dropped backwave.workflows.", "The schema upgraded from v7 lacks backwave.workflows, which a fresh install has."],
            Check(Tables(("jobs", 5), ("agent_control_epoch", 1))));

    [Fact]
    public void AnUpgradedSchemaWithATableAFreshInstallLacks_IsReported()
        => Assert.Equal(
            ["The schema upgraded from v7 has backwave.stray, which a fresh install lacks."],
            Check(Tables(("jobs", 5), ("workflows", 2), ("agent_control_epoch", 1), ("stray", 0))));

    [Fact]
    public void ANewTableSeededOtherwiseThanByAFreshInstall_IsReported()
        => Assert.Equal(
            ["backwave.agent_control_epoch, new since v7, holds 0 row(s) after the migration; a fresh install holds 1."],
            Check(Tables(("jobs", 5), ("workflows", 2), ("agent_control_epoch", 0))));

    [Fact]
    public void AFixtureThatLeavesATableEmpty_IsReported()
        => Assert.Equal(
            ["The v7 fixture leaves backwave.workflows empty, so a row the migration loses there goes unseen."],
            Check(Tables(("jobs", 5), ("workflows", 0), ("agent_control_epoch", 1)), populated: Tables(("jobs", 5), ("workflows", 0))));
}
