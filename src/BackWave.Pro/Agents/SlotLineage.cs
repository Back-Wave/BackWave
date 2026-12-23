using BackWave.Storage;

namespace BackWave.Pro.Agents;

/// <summary>The node executions one slot stands for, and the slots whose work it does.</summary>
/// <param name="Executions">
/// The slot, the slot it continues from, and each slot before that one that only passed the run through
/// (<see cref="AgentRuns.PassesThrough"/>) or appended a fan-out's branches and join; for each of them, every execution it reruns and every held slot whose
/// work it resumes. A governed step continues from the slot that proposed its effect. A wait is every slot from the
/// node that started it, by a delay, a signal wait, or a child start, to the slot that ends it, however each of them
/// handed the wait on: held it, released it, or held for a control. Each slot of the wait is in the set. Once a slot of
/// the wait held it or released it, the node that started it is in <paramref name="AfterAWait"/> instead.
/// </param>
/// <param name="AfterAWait">The node that started a wait that held or released, and the executions the walk reaches past it.</param>
/// <param name="Resumes">The slot itself and, while its parent held the run before doing its work, that parent, nearest first.</param>
/// <param name="Reran">
/// Every execution that the execution whose work the slot does reruns: those the slot and each slot it resumes rerun, and,
/// when its parent released the delay of a rerun again, those that parent's lineage reran.
/// </param>
internal sealed record SlotLineage(
    IReadOnlySet<Guid> Executions, IReadOnlySet<Guid> AfterAWait, IReadOnlyList<(Guid Id, AgentSlot Slot)> Resumes, IReadOnlySet<Guid> Reran)
{
    /// <summary>How many times the execution whose work the slot does was rerun.</summary>
    public int Reruns => Reran.Count;

    /// <summary>The first slot of the held chain this slot resumes, or the slot itself: the slot whose work it does.</summary>
    public Guid Original => Resumes[^1].Id;

    /// <summary>
    /// The lineage of slot <paramref name="id"/> from the committed <paramref name="slots"/> of its run, or the first
    /// ancestor slot that <paramref name="slots"/> lacks. A roll-over passes the run through into a later segment,
    /// so the walk goes on into the segment before, also while the roll-over slot has not committed. It stops at a
    /// slot whose parent is <paramref name="purged"/>: a segment's root after the purge of the segment before, or an
    /// ended slot of a segment the purge has deleted in part, as it does across passes of a bounded batch. The purge
    /// deletes only ended segments, so a parent missing under any other slot is a gap in the store, and the walk
    /// throws. <paramref name="state"/> is the state of slot <paramref name="id"/>'s job.
    /// </summary>
    public static LineageWalk Walk(
        Guid id, AgentSlot slot, JobState state, IReadOnlyDictionary<Guid, RunSlot> slots, Func<Guid, bool>? purged = null)
    {
        var (executions, afterAWait, reran) = (new HashSet<Guid>(), new HashSet<Guid>(), new HashSet<Guid>());
        var reached = executions;
        var resumes = new List<(Guid, AgentSlot)> { (id, slot) };
        var (at, payload, atState, output, rolledOver, reach) = (id, slot, state, (SlotOutput?)null, false, Reach.Start);
        var (resuming, rerunning, waited) = (true, true, false);
        while (true)
        {
            reached.Add(at);
            reached.UnionWith(payload.Reruns ?? []);
            if (rerunning)
            {
                reran.UnionWith(payload.Reruns ?? []);
            }
            if (payload.Parent is not { } parentId)
            {
                break;
            }
            if (!slots.TryGetValue(parentId, out var parent))
            {
                if (purged?.Invoke(parentId) != true)
                {
                    return new LineageWalk.Needs(parentId);
                }
                if (payload.Continues is null && !atState.IsTerminal())
                {
                    throw new InvalidOperationException($"Slot {at} continues from slot {parentId}, which does not exist.");
                }
                break;
            }
            var held = parent.Output is SlotOutput.Paused;
            reach = reach switch
            {
                Reach.Start => Reach.Continued,
                Reach.Continued when rolledOver || AgentRuns.PassesThrough(output) || output is SlotOutput.Forked => Reach.Continued,
                _ when held => Reach.Resumed,
                _ => Reach.None,
            };
            if (reach == Reach.None)
            {
                break;
            }
            waited |= reach == Reach.Continued && output is SlotOutput.Held or SlotOutput.Released;
            if (waited && parent.Output is SlotOutput.Suspended or SlotOutput.Delayed or SlotOutput.Spawning)
            {
                reached = afterAWait;
            }
            resuming &= held;
            rerunning &= held || parent.Output is SlotOutput.Released { Rerun: not null };
            if (resuming)
            {
                resumes.Add((parentId, parent.Payload));
            }
            (at, payload, atState, output, rolledOver) = (parentId, parent.Payload, parent.Job.State, parent.Output, payload.Continues is not null);
        }
        return new LineageWalk.Known(new SlotLineage(executions, afterAWait, resumes, reran));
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

        /// <summary>The walk ends.</summary>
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
