using BackWave.Pro.Agents;

namespace BackWave.Pro.Dashboard;

internal abstract record StepEntry
{
    private StepEntry()
    {
    }

    public sealed record Step(int Number, AgentSlotView Slot) : StepEntry;

    public sealed record FanOut(AgentSlotView Fork, string Join, IReadOnlyList<FanOutLane> Lanes) : StepEntry
    {
        public DateTimeOffset? Start => Lanes.Select(l => l.Start).Where(s => s is not null).Min();

        public DateTimeOffset? End => Lanes.All(l => l.End is not null) ? Lanes.Max(l => l.End) : null;
    }

    public sealed record ApprovalWait(AgentSlotView Asked, AgentSlotDecision.AwaitApproval Request, AgentSlotView? Decider, AgentSlotView? Outcome)
        : StepEntry
    {
        public DateTimeOffset? Since => Asked.EndedAt ?? Asked.QueuedAt;

        public DateTimeOffset? AnsweredAt => Decider is { } decider ? decider.StartedAt ?? decider.EndedAt : null;
    }

    public sealed record HoldNote(AgentSlotView Slot, AgentWaitReason Reason, Guid? ControlId, AgentSlotView? Resumed) : StepEntry;

    public sealed record ChildRun(AgentSlotView Slot, Guid ChildRunId, string? Agent) : StepEntry;

    public sealed record DelayNote(AgentSlotView Slot, DateTimeOffset Until, string Next, AgentSlotView? Asked, AgentSlotView? Resumed) : StepEntry;

    public sealed record Earlier(int Slots) : StepEntry;
}

internal sealed record FanOutLane(string Branch, string Node, IReadOnlyList<LaneSlot> Slots)
{
    public DateTimeOffset? Start => Slots.Select(s => s.Slot.StartedAt ?? s.Slot.QueuedAt).Where(t => t is not null).Min();

    public DateTimeOffset? End => Slots is [.., { Slot: { EndedAt: { } ended } last }] && last.Decision is not AgentSlotDecision.Hold ? ended : null;
}

internal sealed record LaneSlot(int Number, AgentSlotView Slot);

internal enum BranchEnd
{
    Completed,

    Failed,

    Skipped,

    Open,
}

internal sealed record BranchOutcome(string Branch, string Node, BranchEnd Outcome, string? Reason, AgentSlotView? Slot);

internal sealed record SlotWait(Guid ExecutionId, AgentWait Wait);

internal static class AgentSteps
{
    public static IReadOnlyList<StepEntry> Build(IReadOnlyList<AgentSlotView> slots, bool showSystem, int? limit, GraphKey? node = null)
    {
        var lanes = LanesOf(slots);
        var shown = new bool[slots.Count];
        var entries = new List<(StepEntry Entry, int First, int Last)>();
        var number = 0;
        var last = 0;
        for (var i = 0; i < slots.Count; i++)
        {
            if (shown[i])
            {
                continue;
            }
            var slot = slots[i];
            last = i;
            Show(i);
            StepEntry? entry = slot.Decision switch
            {
                AgentSlotDecision.Fork fork when lanes.TryGetValue(i, out var members) => FanOutOf(slot, fork, members),
                AgentSlotDecision.AwaitApproval asked => ApprovalOf(i, asked),
                AgentSlotDecision.Hold hold => new StepEntry.HoldNote(slot, hold.Reason, hold.ControlId, Next(i, s => s.Branch == slot.Branch)),
                AgentSlotDecision.WaitOn { ChildRunId: { } child } => ChildOf(i, child),
                AgentSlotDecision.Release release => new StepEntry.DelayNote(
                    slot, release.Until, release.Next, Before(i, s => s.Branch == slot.Branch && s.Decision is AgentSlotDecision.Delay),
                    Next(i, s => s.Branch == slot.Branch)),
                _ when slot.PassesThrough() && !showSystem && slot.Decision is not AgentSlotDecision.Refuse && !EndsTheRunAt(node, slot) => null,
                _ => new StepEntry.Step(++number, slot),
            };
            if (entry is not null)
            {
                entries.Add((entry, i, last));
            }
        }
        return limit is { } keep ? Trim(entries, slots.Count, keep) : [.. entries.Select(e => e.Entry)];

        // A node filter shows the system slot that ended the run at that node, which is where its graph state comes from.
        static bool EndsTheRunAt(GraphKey? node, AgentSlotView slot) => node is not null && slot.Decision is AgentSlotDecision.End && GraphKey.Of(slot) == node;

        StepEntry FanOutOf(AgentSlotView fork, AgentSlotDecision.Fork decision, IReadOnlyDictionary<string, List<int>> members)
        {
            var built = new List<FanOutLane>(decision.Branches.Count);
            foreach (var route in decision.Branches)
            {
                var laneSlots = new List<LaneSlot>();
                foreach (var index in members.GetValueOrDefault(route.Name) ?? [])
                {
                    Show(index);
                    laneSlots.Add(new LaneSlot(++number, slots[index]));
                }
                built.Add(new FanOutLane(route.Name, route.Node, laneSlots));
            }
            return new StepEntry.FanOut(fork, decision.Join, built);
        }

        StepEntry ApprovalOf(int first, AgentSlotDecision.AwaitApproval asked)
        {
            for (var j = first + 1; j < slots.Count && slots[j].Decision is AgentSlotDecision.AwaitApproval again && again.ActionId == asked.ActionId; j++)
            {
                Show(j);
            }
            var effect = slots[first].Effect;
            var decider = Next(first, s => s.Kind == AgentSlotKind.Governed && s.Effect == effect && s.Decision is not AgentSlotDecision.AwaitApproval);
            var outcome = Next(first, s => s.Kind == AgentSlotKind.Governed && s.Effect == effect && s.Decision switch
            {
                AgentSlotDecision.Govern govern => govern.ActionId == asked.ActionId,
                AgentSlotDecision.End or AgentSlotDecision.Refuse => true,
                null => s.Status is AgentSlotStatus.Running or AgentSlotStatus.Retrying or AgentSlotStatus.Failed or AgentSlotStatus.Cancelled,
                _ => false,
            });
            return new StepEntry.ApprovalWait(slots[first], asked, decider, outcome);
        }

        StepEntry ChildOf(int first, Guid child)
        {
            for (var j = first + 1; j < slots.Count && slots[j].Decision is AgentSlotDecision.WaitOn { ChildRunId: var again } && again == child; j++)
            {
                Show(j);
            }
            var started = slots.Take(first).Select(s => s.Decision).OfType<AgentSlotDecision.StartChild>().LastOrDefault();
            return new StepEntry.ChildRun(slots[first], child, started?.Agent);
        }

        AgentSlotView? Next(int after, Func<AgentSlotView, bool> match)
        {
            for (var j = after + 1; j < slots.Count; j++)
            {
                if (match(slots[j]))
                {
                    return slots[j];
                }
            }
            return null;
        }

        AgentSlotView? Before(int at, Func<AgentSlotView, bool> match)
        {
            for (var j = at - 1; j >= 0; j--)
            {
                if (match(slots[j]))
                {
                    return slots[j];
                }
            }
            return null;
        }

        void Show(int index)
        {
            shown[index] = true;
            last = Math.Max(last, index);
        }
    }

    private static Dictionary<int, IReadOnlyDictionary<string, List<int>>> LanesOf(IReadOnlyList<AgentSlotView> slots)
    {
        var lanes = new Dictionary<int, IReadOnlyDictionary<string, List<int>>>();
        var forkOf = new Dictionary<string, Dictionary<string, List<int>>>(StringComparer.Ordinal);
        for (var i = 0; i < slots.Count; i++)
        {
            if (slots[i].Decision is AgentSlotDecision.Fork fork)
            {
                var members = fork.Branches.ToDictionary(b => b.Name, _ => new List<int>(), StringComparer.Ordinal);
                lanes[i] = members;
                foreach (var route in fork.Branches)
                {
                    forkOf[route.Name] = members;
                }
            }
            else if (slots[i].Branch is { } branch && forkOf.TryGetValue(branch, out var members))
            {
                members[branch].Add(i);
            }
        }
        return lanes;
    }

    private static IReadOnlyList<StepEntry> Trim(List<(StepEntry Entry, int First, int Last)> entries, int count, int keep)
    {
        var from = Math.Max(0, count - keep);
        while (true)
        {
            var first = entries.Where(e => e.Last >= from).Select(e => e.First).DefaultIfEmpty(count).Min();
            if (first >= from)
            {
                break;
            }
            from = first;
        }
        var kept = entries.Where(e => e.Last >= from).ToList();
        var hidden = kept.Count == 0 ? count : kept[0].First;
        var shown = kept.Select(e => e.Entry);
        return hidden == 0 ? [.. shown] : [new StepEntry.Earlier(hidden), .. shown];
    }

    public static IEnumerable<Guid> SlotsOf(IEnumerable<StepEntry> entries)
    {
        foreach (var entry in entries)
        {
            IEnumerable<AgentSlotView?> slots = entry switch
            {
                StepEntry.Step step => [step.Slot],
                StepEntry.FanOut fan => [fan.Fork, .. fan.Lanes.SelectMany(l => l.Slots).Select(s => s.Slot)],
                StepEntry.ApprovalWait wait => [wait.Asked, wait.Decider, wait.Outcome],
                StepEntry.HoldNote note => [note.Slot, note.Resumed],
                StepEntry.ChildRun child => [child.Slot],
                StepEntry.DelayNote delay => [delay.Slot, delay.Asked, delay.Resumed],
                _ => [],
            };
            foreach (var slot in slots)
            {
                if (slot is not null)
                {
                    yield return slot.ExecutionId;
                }
            }
        }
    }

    public static IReadOnlyList<AgentSlotView> VisitsOf(GraphKey key, IReadOnlyList<AgentSlotView> all)
        => [.. all.Where(s => s.IsVisit() && GraphKey.Of(s) == key)];

    public static IReadOnlyList<AgentSlotView> Visits(AgentSlotView slot, IReadOnlyList<AgentSlotView> all)
        => slot.IsVisit() && GraphKey.Of(slot) is { } key ? VisitsOf(key, all) : [slot];

    public static Guid? DefaultSelection(AgentRun run, IReadOnlyList<AgentSlotView> slots)
    {
        if (run.Status == AgentRunStatus.Waiting && CurrentSlot(run, slots) is { } waiting)
        {
            return waiting.ExecutionId;
        }
        var segment = slots is [.., var last] ? last.Segment : (Guid?)null;
        return slots.LastOrDefault(s => s.Status is AgentSlotStatus.Running or AgentSlotStatus.Retrying)?.ExecutionId
            ?? slots.LastOrDefault(s => s.Status == AgentSlotStatus.Failed && s.Segment == segment && !slots.Any(r => r.RerunOf == s.ExecutionId))?.ExecutionId
            ?? slots.LastOrDefault(s => s.Kind == AgentSlotKind.Node && s.IsVisit())?.ExecutionId;
    }

    public static AgentSlotView? CurrentSlot(AgentRun run, IReadOnlyList<AgentSlotView> slots)
    {
        if (run.Status is not (AgentRunStatus.Running or AgentRunStatus.Waiting))
        {
            return null;
        }
        return (run.Wait?.ExecutionId is { } id ? slots.FirstOrDefault(s => s.ExecutionId == id) : null)
            ?? (run.Wait?.Reason is AgentWaitReason.Paused or AgentWaitReason.Quarantined ? HeldAt(run.Wait.Reason, slots) : null)
            ?? slots.FirstOrDefault(s => s.Status is AgentSlotStatus.Running or AgentSlotStatus.Retrying)
            ?? slots.LastOrDefault(s => s.IsOpen());
    }

    public static AgentSlotDecision.Hold? HoldingDecision(AgentRun run, IReadOnlyList<AgentSlotView> slots)
    {
        if (CurrentSlot(run, slots) is not { } held)
        {
            return null;
        }
        var past = false;
        for (var i = slots.Count - 1; i >= 0; i--)
        {
            if (past && slots[i].Branch == held.Branch)
            {
                return slots[i].Decision is AgentSlotDecision.Hold hold && hold.Reason == run.Wait?.Reason ? hold : null;
            }
            past |= slots[i].ExecutionId == held.ExecutionId;
        }
        return null;
    }

    private static AgentSlotView? HeldAt(AgentWaitReason reason, IReadOnlyList<AgentSlotView> slots)
    {
        for (var i = 0; i < slots.Count; i++)
        {
            if (slots[i].Decision is not AgentSlotDecision.Hold hold || hold.Reason != reason)
            {
                continue;
            }
            var branch = slots[i].Branch;
            for (var j = i + 1; j < slots.Count; j++)
            {
                if (slots[j].Branch == branch)
                {
                    if (slots[j].Status == AgentSlotStatus.Queued)
                    {
                        return slots[j];
                    }
                    break;
                }
            }
        }
        return null;
    }

    public static SlotWait? WaitOf(AgentRun run, IReadOnlyList<AgentSlotView> slots)
        => run is { Status: AgentRunStatus.Waiting, Wait: { } wait } && CurrentSlot(run, slots) is { } slot ? new SlotWait(slot.ExecutionId, wait) : null;

    public static bool IsDimmed(GraphKey? filter, AgentSlotView slot) => filter is not null && GraphKey.Of(slot) != filter;

    public static IReadOnlyList<BranchOutcome> JoinOutcomes(AgentSlotView join, IReadOnlyList<AgentSlotView> all)
    {
        var at = -1;
        for (var i = 0; i < all.Count; i++)
        {
            at = all[i].ExecutionId == join.ExecutionId ? i : at;
        }
        if (at < 0 || join is not { Kind: AgentSlotKind.Node, Branch: null, Node: { } node })
        {
            return [];
        }
        var reruns = join.RerunOf;
        for (var i = at - 1; i >= 0; i--)
        {
            var before = all[i];
            if (before.ExecutionId == reruns)
            {
                reruns = before.RerunOf;
                continue;
            }
            if (before.Decision is AgentSlotDecision.Fork fork && fork.Join == node)
            {
                return [.. fork.Branches.Select(route => OutcomeOf(route, LastOfBranch(all, i, route.Name)))];
            }
            if (before.Branch is null && !before.PassesThrough())
            {
                return [];
            }
        }
        return [];
    }

    private static AgentSlotView? LastOfBranch(IReadOnlyList<AgentSlotView> all, int fork, string branch)
    {
        AgentSlotView? last = null;
        for (var i = fork + 1; i < all.Count; i++)
        {
            if (all[i].Decision is AgentSlotDecision.Fork next && next.Branches.Any(b => b.Name == branch))
            {
                break;
            }
            last = all[i].Branch == branch ? all[i] : last;
        }
        return last;
    }

    private static BranchOutcome OutcomeOf(AgentBranchRoute route, AgentSlotView? slot) => slot switch
    {
        { Decision: AgentSlotDecision.Complete } => new(route.Name, route.Node, BranchEnd.Completed, null, slot),
        { Decision: AgentSlotDecision.Fail fail } => new(route.Name, route.Node, BranchEnd.Failed, fail.Reason, slot),
        { Decision: AgentSlotDecision.Refuse refuse } => new(route.Name, route.Node, BranchEnd.Failed, refuse.Reason, slot),
        { Decision: AgentSlotDecision.End end } => new(route.Name, route.Node, BranchEnd.Skipped, $"run {end.Status.ToString().ToLowerInvariant()}", slot),
        { Status: AgentSlotStatus.Failed } => new(route.Name, route.Node, BranchEnd.Failed, null, slot),
        { Status: AgentSlotStatus.Cancelled } => new(route.Name, route.Node, BranchEnd.Skipped, "cancelled", slot),
        _ => new(route.Name, route.Node, BranchEnd.Open, null, slot),
    };
}
