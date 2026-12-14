namespace BackWave.Pro.Agents;

/// <summary>The segments of a run: the workflows it rolls over into, each derived from the one before.</summary>
internal static class RunSegments
{
    /// <summary>The segment a run rolls over into from <paramref name="segment"/>.</summary>
    public static Guid Next(Guid segment) => LineageIds.Derive(segment, "continue");
}
