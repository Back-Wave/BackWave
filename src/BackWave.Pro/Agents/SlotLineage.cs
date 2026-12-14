namespace BackWave.Pro.Agents;

/// <summary>
/// The node executions one slot stands for, so every execution control on one of them applies to the slot,
/// and the slots whose work the slot does.
/// </summary>
/// <param name="Executions">
/// The slot itself and every execution it takes the place of or continues: each execution it or a held slot it
/// resumes runs again as a rerun; each held slot whose work it resumes; the slot it continues from; and, before
/// that one, each slot that only passed the run through (<see cref="AgentRuns.PassesThrough"/>), back to the node
/// whose output the run goes on from. Each slot in that walk adds what it takes the place of, its reruns and the
/// held slots whose work it resumes, so a control reaches a continuation however the slot before it was rerun or
/// held. A governed step continues from the slot that proposed its effect, so that slot is one of them.
/// </param>
/// <param name="Resumes">The slot itself and, while its parent held the run before doing its work, that parent, nearest first.</param>
internal sealed record SlotLineage(IReadOnlySet<Guid> Executions, IReadOnlyList<(Guid Id, AgentSlot Slot)> Resumes)
{
    /// <summary>How many times the execution whose work the slot does was rerun: the distinct executions the slots of <see cref="Resumes"/> run again.</summary>
    public int Reruns => Resumes.SelectMany(r => r.Slot.Reruns ?? []).Distinct().Count();

    /// <summary>
    /// The lineage of slot <paramref name="id"/>, whose payload is <paramref name="slot"/>, from the committed
    /// <paramref name="slots"/> of its run, or the first ancestor slot the walk needs and <paramref name="slots"/>
    /// does not hold.
    /// </summary>
    public static LineageWalk Walk(Guid id, AgentSlot slot, IReadOnlyDictionary<Guid, RunSlot> slots)
    {
        var executions = new HashSet<Guid>();
        var resumes = new List<(Guid, AgentSlot)> { (id, slot) };
        var (at, payload, output, reach) = (id, slot, (SlotOutput?)null, Reach.Start);
        var resuming = true;
        while (true)
        {
            executions.Add(at);
            executions.UnionWith(payload.Reruns ?? []);
            if (payload.Parent is not { } parentId)
            {
                break;
            }
            if (!slots.TryGetValue(parentId, out var parent))
            {
                return new LineageWalk.Needs(parentId);
            }
            var held = parent.Output is SlotOutput.Paused;
            reach = reach switch
            {
                Reach.Start => Reach.Continued,
                Reach.Continued when AgentRuns.PassesThrough(output) => Reach.Continued,
                _ when held => Reach.Resumed,
                _ => Reach.None,
            };
            if (reach == Reach.None)
            {
                break;
            }
            resuming &= held;
            if (resuming)
            {
                resumes.Add((parentId, parent.Payload));
            }
            (at, payload, output) = (parentId, parent.Payload, parent.Output);
        }
        return new LineageWalk.Known(new SlotLineage(executions, resumes));
    }

    /// <summary>What the slot the walk is at is to the slot whose lineage it reads.</summary>
    private enum Reach
    {
        /// <summary>The slot itself.</summary>
        Start,

        /// <summary>A slot it continues from.</summary>
        Continued,

        /// <summary>A held slot whose work a slot of the walk resumes.</summary>
        Resumed,

        /// <summary>None: the walk ends.</summary>
        None,
    }
}

/// <summary>Where a <see cref="SlotLineage.Walk"/> got to.</summary>
internal abstract record LineageWalk
{
    private LineageWalk()
    {
    }

    /// <summary>The walk read every slot it needs.</summary>
    public sealed record Known(SlotLineage Lineage) : LineageWalk;

    /// <summary>The walk needs slot <paramref name="SlotId"/>, with its committed output, to go on.</summary>
    public sealed record Needs(Guid SlotId) : LineageWalk;
}
