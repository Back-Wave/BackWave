namespace BackWave.Agents.Simulation;

/// <summary>The fixed seeds of the PR battery. Long sweeps run through the console runner and never gate.</summary>
internal static class Battery
{
    public static IEnumerable<ulong> Seeds => Enumerable.Range(1, 16).Select(seed => (ulong)seed);
}
