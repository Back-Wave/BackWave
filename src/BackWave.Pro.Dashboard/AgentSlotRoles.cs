using BackWave.Pro.Agents;

namespace BackWave.Pro.Dashboard;

internal static class AgentSlotRoles
{
    public static bool PassesThrough(this AgentSlotView slot) => slot.Kind == AgentSlotKind.PassThrough
        || slot.Decision is AgentSlotDecision.Fork or AgentSlotDecision.Release or AgentSlotDecision.WaitOn
            or AgentSlotDecision.Hold or AgentSlotDecision.End { NodeRan: false } or AgentSlotDecision.RollOver;

    public static bool IsOpen(this AgentSlotView slot)
        => slot.Status is AgentSlotStatus.Queued or AgentSlotStatus.Running or AgentSlotStatus.Retrying;

    public static bool IsVisit(this AgentSlotView slot) => !slot.PassesThrough()
        && slot.Decision is not AgentSlotDecision.AwaitApproval
        && (slot.IsOpen() || slot.Attempts > 0);
}
