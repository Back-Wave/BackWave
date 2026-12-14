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
    public static async Task<IReadOnlyList<T>> MinimizeAsync<T>(IReadOnlyList<T> entries, Func<IReadOnlyList<T>, Task<bool>> reproduces, int budget)
    {
        var tried = new Dictionary<string, bool>();
        async Task<bool> Try(List<int> candidate)
        {
            var key = string.Join(',', candidate);
            if (!tried.TryGetValue(key, out var result))
            {
                if (tried.Count >= budget)
                {
                    return false;
                }
                result = await reproduces([.. candidate.Select(i => entries[i])]);
                tried.Add(key, result);
            }
            return result;
        }

        async Task<List<int>?> FirstAsync(IEnumerable<List<int>> candidates)
        {
            foreach (var candidate in candidates)
            {
                if (await Try(candidate))
                {
                    return candidate;
                }
            }
            return null;
        }

        var current = Enumerable.Range(0, entries.Count).ToList();
        if (current.Count > 0 && await Try([]))
        {
            return [];
        }
        var granularity = 2;
        while (current.Count >= 2 && tried.Count < budget)
        {
            var chunks = Split(current, granularity);
            if (await FirstAsync(chunks) is { } subset)
            {
                current = subset;
                granularity = 2;
                continue;
            }
            if (chunks.Count > 2 && await FirstAsync(chunks.Select(chunk => current.Except(chunk).ToList())) is { } complement)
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
