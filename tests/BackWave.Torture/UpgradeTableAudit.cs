namespace BackWave.Torture;

internal static class UpgradeTableAudit
{
    public const string Invariant = "UpgradeTables";

    public static IReadOnlyList<TortureViolation> Check(
        int priorVersion,
        IReadOnlyDictionary<string, long> populated,
        IReadOnlyDictionary<string, long> migrated,
        IReadOnlyDictionary<string, long> freshInstall)
    {
        var violations = new List<TortureViolation>();
        foreach (var (table, rows) in populated.OrderBy(entry => entry.Key, StringComparer.Ordinal))
        {
            if (rows == 0)
            {
                violations.Add(new TortureViolation(Invariant,
                    $"The v{priorVersion} fixture leaves backwave.{table} empty, so a row the migration loses there goes unseen."));
            }

            if (!migrated.TryGetValue(table, out var after))
            {
                violations.Add(new TortureViolation(Invariant, $"The migration from v{priorVersion} dropped backwave.{table}."));
            }
            else if (after != rows)
            {
                violations.Add(new TortureViolation(Invariant,
                    $"backwave.{table} held {rows} row(s) at v{priorVersion} and {after} after the migration."));
            }
        }

        foreach (var table in freshInstall.Keys.Except(migrated.Keys).Order(StringComparer.Ordinal))
        {
            violations.Add(new TortureViolation(Invariant,
                $"The schema upgraded from v{priorVersion} lacks backwave.{table}, which a fresh install has."));
        }

        foreach (var table in migrated.Keys.Except(freshInstall.Keys).Order(StringComparer.Ordinal))
        {
            violations.Add(new TortureViolation(Invariant,
                $"The schema upgraded from v{priorVersion} has backwave.{table}, which a fresh install lacks."));
        }

        foreach (var (table, rows) in migrated.OrderBy(entry => entry.Key, StringComparer.Ordinal))
        {
            if (!populated.ContainsKey(table) && freshInstall.TryGetValue(table, out var seeded) && rows != seeded)
            {
                violations.Add(new TortureViolation(Invariant,
                    $"backwave.{table}, new since v{priorVersion}, holds {rows} row(s) after the migration; a fresh install holds {seeded}."));
            }
        }

        return violations;
    }
}
