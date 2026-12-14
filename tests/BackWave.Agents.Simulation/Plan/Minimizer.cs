namespace BackWave.Agents.Simulation.Plan;

/// <summary>
/// Delta debugging (ddmin) over a list: the smallest sublist it finds, in the original order, for which the
/// failure still reproduces. The input is the floor, so a run that finds nothing smaller returns it unchanged.
/// </summary>
internal static class Minimizer
{
    /// <param name="entries">The entries of a failing case.</param>
    /// <param name="reproduces">True when a sublist still fails the same way.</param>
    /// <param name="budget">The most sublists to try. The search stops with the smallest so far when it runs out.</param>
    public static IReadOnlyList<T> Minimize<T>(IReadOnlyList<T> entries, Func<IReadOnlyList<T>, bool> reproduces, int budget)
    {
        var tried = new Dictionary<string, bool>();
        bool Try(List<int> candidate)
        {
            var key = string.Join(',', candidate);
            if (!tried.TryGetValue(key, out var result))
            {
                if (tried.Count >= budget)
                {
                    return false;
                }
                result = reproduces([.. candidate.Select(i => entries[i])]);
                tried.Add(key, result);
            }
            return result;
        }

        var current = Enumerable.Range(0, entries.Count).ToList();
        if (current.Count > 0 && Try([]))
        {
            return [];
        }
        var granularity = 2;
        while (current.Count >= 2 && tried.Count < budget)
        {
            var chunks = Split(current, granularity);
            if (chunks.FirstOrDefault(Try) is { } subset)
            {
                current = subset;
                granularity = 2;
                continue;
            }
            if (chunks.Count > 2 && chunks.Select(chunk => current.Except(chunk).ToList()).FirstOrDefault(Try) is { } complement)
            {
                current = complement;
                granularity = Math.Max(granularity - 1, 2);
                continue;
            }
            if (granularity >= current.Count)
            {
                break;
            }
            granularity = Math.Min(granularity * 2, current.Count);
        }
        return [.. current.Select(i => entries[i])];
    }

    private static List<List<int>> Split(List<int> items, int parts)
    {
        parts = Math.Min(parts, items.Count);
        var chunks = new List<List<int>>(parts);
        var start = 0;
        for (var part = 0; part < parts; part++)
        {
            var end = start + ((items.Count - start) / (parts - part));
            chunks.Add(items.GetRange(start, end - start));
            start = end;
        }
        return chunks;
    }
}
