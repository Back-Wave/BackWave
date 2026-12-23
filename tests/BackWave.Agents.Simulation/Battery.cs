namespace BackWave.Agents.Simulation;

/// <summary>
/// The fixed seeds of the PR battery: enough that every kind of attempt crashes at every point it reaches, by
/// kill and by pause (<see cref="CoverageTests"/>). Long sweeps run through the console runner and never gate.
/// </summary>
internal static class Battery
{
    public static IEnumerable<ulong> Seeds => Enumerable.Range(1, 256).Select(seed => (ulong)seed);
}
