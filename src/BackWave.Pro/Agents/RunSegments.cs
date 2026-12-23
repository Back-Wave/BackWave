using System.Text.Json;
using BackWave.Storage;

namespace BackWave.Pro.Agents;

/// <summary>
/// The segments of a run: the first is the workflow with the run's id, and each later one is derived from the one
/// before, the workflow the run rolled over into from it. Every segment's run index holds the run's <c>$run</c> row.
/// </summary>
internal static class RunSegments
{
    private const int PageSize = 100;

    /// <summary>The most segments a walk of a run's chain passes: a million segments of one node execution each.</summary>
    private const int MaxSegments = 1_000_000;

    /// <summary>The segment a run rolls over into from <paramref name="segment"/>.</summary>
    public static Guid Next(Guid segment) => LineageIds.Derive(segment, "continue");

    /// <summary>
    /// <paramref name="kept"/>, the segments of run <paramref name="runId"/> that a purge left, in the order the run
    /// rolled over through them.
    /// </summary>
    public static IReadOnlyList<Guid> Order(Guid runId, IReadOnlyCollection<Guid> kept)
    {
        var left = kept.ToHashSet();
        var ordered = new List<Guid>(left.Count);
        for (var (segment, walked) = (runId, 0); left.Count > 0; (segment, walked) = (Next(segment), walked + 1))
        {
            if (walked == MaxSegments)
            {
                throw new InvalidOperationException($"Agent run {runId}: workflow {left.First()} has the run's $run row and is not one of its segments.");
            }
            if (left.Remove(segment))
            {
                ordered.Add(segment);
            }
        }
        return ordered;
    }

    /// <summary>
    /// The segments of run <paramref name="runId"/> that the store indexes now, in order. With none indexed, the
    /// run's id alone: a workflow stored without its run index rows, or none at all.
    /// </summary>
    public static async ValueTask<IReadOnlyList<Guid>> OfAsync(IJobStore store, Guid runId, CancellationToken cancellationToken)
    {
        var index = store as IRunIndexStore ?? throw AgentCatalog.MissingCapability(store);
        var kept = new List<Guid>();
        Guid? after = null;
        while (await index.FindRunsAsync(ReservedKeys.Run, runId.ToString("D"), after, PageSize, cancellationToken).ConfigureAwait(false)
               is { Count: > 0 } page)
        {
            kept.AddRange(page);
            after = page[^1];
        }
        return kept.Count == 0 ? [runId] : Order(runId, kept);
    }

    /// <summary>True when the run index finds a segment of run <paramref name="runId"/>, also when the purge deleted its first.</summary>
    public static async ValueTask<bool> ExistsAsync(IJobStore store, Guid runId, CancellationToken cancellationToken)
    {
        var index = store as IRunIndexStore ?? throw AgentCatalog.MissingCapability(store);
        return await index.FindRunsAsync(ReservedKeys.Run, runId.ToString("D"), null, 1, cancellationToken).ConfigureAwait(false) is { Count: > 0 };
    }

    /// <summary>The segment run <paramref name="runId"/> goes on in now, as <see cref="OfAsync"/> finds it.</summary>
    public static async ValueTask<Guid> CurrentAsync(IJobStore store, Guid runId, CancellationToken cancellationToken)
        => (await OfAsync(store, runId, cancellationToken).ConfigureAwait(false))[^1];

    /// <summary>
    /// The run whose segment <paramref name="workflowId"/> is, from the segment's own <c>$run</c> row, or null when the
    /// store holds no such row.
    /// </summary>
    public static async ValueTask<Guid?> RunOfAsync(IJobStore store, Guid workflowId, CancellationToken cancellationToken)
    {
        var index = store as IRunIndexStore ?? throw AgentCatalog.MissingCapability(store);
        var rows = await index.GetRunAttributesAsync(workflowId, cancellationToken).ConfigureAwait(false);
        return rows.FirstOrDefault(row => row.Key == ReservedKeys.Run) is { } run ? Guid.Parse(run.Value) : null;
    }

    public static async ValueTask<RunGraph?> ReadAsync(IJobStore store, Guid runId, CancellationToken cancellationToken)
    {
        var segments = await OfAsync(store, runId, cancellationToken).ConfigureAwait(false);
        var kept = new List<SegmentSlots>(segments.Count);
        foreach (var segment in segments)
        {
            if (await ReadSegmentAsync(store, segment, cancellationToken).ConfigureAwait(false) is { } read)
            {
                kept.Add(read);
            }
        }
        return kept is [var first, ..]
            ? new RunGraph(first.Seed, first.RootId, kept, kept.SelectMany(read => read.Slots).ToDictionary(slot => slot.Job.JobId))
            : null;
    }

    public static async ValueTask<SegmentSlots?> ReadSegmentAsync(IJobStore store, Guid segment, CancellationToken cancellationToken)
    {
        var blobs = store as IStateBlobStore ?? throw AgentCatalog.MissingCapability(store);
        if (await store.GetWorkflowAsync(segment, cancellationToken).ConfigureAwait(false) is not { } graph
            || AgentRuns.Root(graph) is not var (root, seed))
        {
            return null;
        }
        var members = graph.Members.Where(m => m.WireName == AgentSlot.WireName).OrderBy(m => m.Sequence).ToList();
        var outputs = await AgentSlotRunner.ReadOutputsAsync(store, members, cancellationToken).ConfigureAwait(false);
        var slots = new List<RunSlot>(members.Count);
        foreach (var member in members)
        {
            var payload = JsonSerializer.Deserialize(member.Payload.Span, AgentJson.Default.AgentSlot)!;
            var output = outputs.GetValueOrDefault(member.JobId);
            var continued = payload.Continues is { } address
                ? await AgentSlotRunner.ReadOutputAtAsync(blobs, seed, segment, address, cancellationToken).ConfigureAwait(false)
                : null;
            slots.Add(new RunSlot(member, payload, output, continued));
        }
        return new SegmentSlots(segment, root.JobId, seed, slots);
    }
}

internal sealed record RunGraph(AgentSeed Seed, Guid RootId, IReadOnlyList<SegmentSlots> Kept, IReadOnlyDictionary<Guid, RunSlot> Slots)
{
    public IReadOnlyList<Guid> Segments => [.. Kept.Select(read => read.Segment)];

    /// <summary>The segment the run goes on in now.</summary>
    public Guid Current => Kept[^1].Segment;
}

internal sealed record SegmentSlots(Guid Segment, Guid RootId, AgentSeed Seed, IReadOnlyList<RunSlot> Slots);
