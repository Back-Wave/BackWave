using BackWave.Agents.Simulation.Harness;
using BackWave.Pro.Agents;
using BackWave.Storage;

namespace BackWave.Agents.Simulation.Invariants;

internal static class SlotAgreement
{
    public static Finding? Check(RunView view, AgentRun run, IReadOnlyList<AgentSlotView> listed)
    {
        var shown = run.History.Select(e => (e, Pending: false))
            .Concat(run.Pending.Select(e => (e, Pending: true)))
            .Where(x => IsAppended(view, x.e.ExecutionId))
            .Select(x => $"{x.e.ExecutionId:D} {x.e.Node} {x.e.Branch} {x.e.RerunOf:D} {(x.Pending ? "pending" : "ended")}")
            .Order(StringComparer.Ordinal)
            .ToList();
        var slots = listed
            .Where(slot => slot.Kind == AgentSlotKind.Node && IsNodeExecution(view, slot))
            .Select(s => $"{s.ExecutionId:D} {s.Node} {s.Branch} {s.RerunOf:D} {(Ended(s.Status) ? "ended" : "pending")}")
            .Order(StringComparer.Ordinal)
            .ToList();
        if (shown.SequenceEqual(slots))
        {
            return null;
        }
        return new Finding(
            InvariantId.SlotsAgreeWithRun,
            $"r{view.Index}",
            $"r{view.Index}: GetRunAsync shows only [{string.Join("; ", shown.Except(slots))}], ListSlotsAsync lists only [{string.Join("; ", slots.Except(shown))}]");
    }

    private static bool IsNodeExecution(RunView view, AgentSlotView slot)
    {
        if (!Ended(slot.Status))
        {
            return true;
        }
        if (slot.Attempts == 0
            || slot.Decision is AgentSlotDecision.End { NodeRan: false } or AgentSlotDecision.Refuse or AgentSlotDecision.Hold or AgentSlotDecision.WaitOn)
        {
            return false;
        }
        // A wait slot that a worker claimed and that was cancelled before it decided ran no node, so the run's history
        // leaves it out on purpose. The monitor still lists it, so an operator sees the attempt.
        return slot.Decision is not null || slot.Status != AgentSlotStatus.Cancelled || !IsWait(view, view.Slots[slot.ExecutionId]);
    }

    private static bool IsAppended(RunView view, Guid executionId) => view.Slots.ContainsKey(executionId);

    private static bool IsWait(RunView view, RunSlot slot)
    {
        var parent = slot.Payload.Parent is { } id ? view.Slots.GetValueOrDefault(id) : null;
        var rerunOf = slot.Payload.Reruns is [.., var of] ? view.Slots.GetValueOrDefault(of)?.Job.State : null;
        return AgentSlots.WorkOf(slot, parent, rerunOf, view.Seed, view.StartNode) is SlotWork.Wait;
    }

    private static bool Ended(AgentSlotStatus status) => status is AgentSlotStatus.Committed or AgentSlotStatus.Failed or AgentSlotStatus.Cancelled;
}
