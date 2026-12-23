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
        // The store clamps a page to its MaxMonitorPageSize, and a page shorter than the clamped size is the last.
        var pageSize = Math.Min(PageSize, store.Bounds.MaxMonitorPageSize);
        var kept = new List<Guid>();
        Guid? after = null;
        while (true)
        {
            var page = await index.FindRunsAsync(ReservedKeys.Run, runId.ToString("D"), after, pageSize, cancellationToken).ConfigureAwait(false);
            kept.AddRange(page);
            if (page.Count < pageSize)
            {
                return kept.Count == 0 ? [runId] : Order(runId, kept);
            }
            after = page[^1];
        }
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
        return Graph(kept);
    }

    public static async ValueTask<SegmentSlots?> ReadSegmentAsync(IJobStore store, Guid segment, CancellationToken cancellationToken)
    {
        if (await store.GetWorkflowAsync(segment, cancellationToken).ConfigureAwait(false) is not { } graph
            || AgentRuns.Root(graph) is not var (root, seed))
        {
            return null;
        }
        var outputs = await AgentSlotRunner.ReadOutputsAsync(store, graph.Members.Where(m => m.WireName == AgentSlot.WireName), cancellationToken)
            .ConfigureAwait(false);
        var slots = await SlotsAsync(store, segment, seed, graph.Members, member => outputs.GetValueOrDefault(member.JobId), null, cancellationToken)
            .ConfigureAwait(false);
        return new SegmentSlots(segment, root.JobId, seed, slots);
    }

    public static async ValueTask<RunGraph?> FromMembersAsync(
        IJobStore store, Guid runId, IReadOnlyList<RunMember> members, SettledSlots settled, CancellationToken cancellationToken)
    {
        var bySegment = members.Where(member => member.Job.WorkflowId is not null).GroupBy(member => member.Job.WorkflowId!.Value)
            .ToDictionary(group => group.Key, group => group.ToList());
        var kept = new List<SegmentSlots>(bySegment.Count);
        foreach (var segment in Order(runId, bySegment.Keys))
        {
            var ofSegment = bySegment[segment];
            var jobs = ofSegment.Select(member => member.Job).ToList();
            if (AgentRuns.Root(jobs, ofSegment.Where(member => member.HasParent).Select(member => member.Job.JobId).ToHashSet()) is not var (root, seed))
            {
                continue;
            }
            var outputs = ofSegment.ToDictionary(member => member.Job.JobId, member => member.Output);
            var slots = await SlotsAsync(store, segment, seed, jobs, member => AgentSlotRunner.OutputOf(outputs[member.JobId]), settled, cancellationToken)
                .ConfigureAwait(false);
            kept.Add(new SegmentSlots(segment, root.JobId, seed, slots));
        }
        return Graph(kept);
    }

    private static RunGraph? Graph(List<SegmentSlots> kept)
        => kept is [var first, ..]
            ? new RunGraph(first.Seed, first.RootId, kept, kept.SelectMany(read => read.Slots).ToDictionary(slot => slot.Job.JobId))
            : null;

    private static async ValueTask<IReadOnlyList<RunSlot>> SlotsAsync(
        IJobStore store, Guid segment, AgentSeed seed, IReadOnlyList<JobRecord> members, Func<JobRecord, SlotOutput?> outputOf,
        SettledSlots? settled, CancellationToken cancellationToken)
    {
        var blobs = store as IStateBlobStore ?? throw AgentCatalog.MissingCapability(store);
        var slots = new List<RunSlot>(members.Count);
        foreach (var member in members.Where(m => m.WireName == AgentSlot.WireName).OrderBy(m => m.Sequence))
        {
            if (settled?.Find(seed.RunId, member) is { } known)
            {
                slots.Add(known);
                continue;
            }
            var payload = JsonSerializer.Deserialize(member.Payload.Span, AgentJson.Default.AgentSlot)!;
            var continued = payload.Continues is { } address
                ? await AgentSlotRunner.ReadOutputAtAsync(blobs, seed, segment, address, cancellationToken).ConfigureAwait(false)
                : null;
            var slot = new RunSlot(member, payload, outputOf(member), continued);
            settled?.Keep(seed.RunId, slot);
            slots.Add(slot);
        }
        return slots;
    }
}

internal sealed record RunGraph(AgentSeed Seed, Guid RootId, IReadOnlyList<SegmentSlots> Kept, IReadOnlyDictionary<Guid, RunSlot> Slots)
{
    public IReadOnlyList<Guid> Segments => [.. Kept.Select(read => read.Segment)];

    /// <summary>The segment the run goes on in now.</summary>
    public Guid Current => Kept[^1].Segment;
}

internal sealed record SegmentSlots(Guid Segment, Guid RootId, AgentSeed Seed, IReadOnlyList<RunSlot> Slots);

internal sealed class SettledSlots
{
    public const int Capacity = 100_000;

    private readonly Dictionary<Guid, Dictionary<Guid, (AgentSlot Payload, SlotOutput? Output, SlotOutput? Continued)>> _byRun = [];
    private int _count;

    public RunSlot? Find(Guid runId, JobRecord member)
        => _byRun.GetValueOrDefault(runId)?.TryGetValue(member.JobId, out var kept) == true
            ? new RunSlot(member, kept.Payload, kept.Output, kept.Continued)
            : null;

    public void Keep(Guid runId, RunSlot slot)
    {
        if (slot.Job.State != JobState.Succeeded)
        {
            return;
        }
        if (_count == Capacity)
        {
            _byRun.Clear();
            _count = 0;
        }
        if (!_byRun.TryGetValue(runId, out var slots))
        {
            _byRun[runId] = slots = [];
        }
        if (slots.TryAdd(slot.Job.JobId, (slot.Payload, slot.Output, slot.Continued)))
        {
            _count++;
        }
    }

    public void Forget(Guid runId)
    {
        if (_byRun.Remove(runId, out var slots))
        {
            _count -= slots.Count;
        }
    }
}
