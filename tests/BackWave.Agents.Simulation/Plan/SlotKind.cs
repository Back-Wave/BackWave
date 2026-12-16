using BackWave.Pro.Agents;

namespace BackWave.Agents.Simulation.Plan;

/// <summary>What one attempt of a job does, as the crash odds and the coverage tally count it.</summary>
internal enum SlotKind
{
    /// <summary>Runs the start node, or the node a parent continued to.</summary>
    Node,

    /// <summary>Runs the one node of a fan-out branch.</summary>
    Branch,

    /// <summary>Runs the join node of a fan-out.</summary>
    Join,

    /// <summary>A pass-through slot that appends the branches and the join of a fan-out.</summary>
    Fork,

    /// <summary>A pass-through slot that appends the successor of a delay.</summary>
    Release,

    /// <summary>Runs the node a delay released.</summary>
    Delayed,

    /// <summary>Takes a signal, times out, or holds a wait.</summary>
    Wait,

    /// <summary>Held the run for a disable or a quarantine.</summary>
    ControlHeld,

    /// <summary>Does the work of a slot that a control held, once the control ended.</summary>
    Resumed,

    /// <summary>A pass-through slot that continues the run in a new segment, whose root does the work that comes next.</summary>
    RollOver,

    /// <summary>Its parent's committed output does not carry the run on to it.</summary>
    NoOp,

    /// <summary>The first pass of a cancel's control sweep.</summary>
    SweepFirstPass,

    /// <summary>The second pass of a cancel's control sweep.</summary>
    SweepSecondPass,

    /// <summary>The resume pass of a lifted disable or a released quarantine.</summary>
    SweepResume,
}

internal static class SlotKinds
{
    /// <summary>
    /// What a slot does, from its payload and its parent's committed output, before a control holds it. A segment's
    /// root does the work of the output its segment continues from.
    /// </summary>
    public static SlotKind Of(AgentSlot slot, SlotOutput? parentOutput) => (slot.Parent, slot.Branch, parentOutput) switch
    {
        (null, _, _) => SlotKind.Node,
        (_, null, var resume) when slot.RollOver && AgentRuns.RollsOver(resume) => SlotKind.RollOver,
        (_, null, SlotOutput.RolledOver rolled) => Of(new AgentSlot(rolled.From), rolled.Resume),
        (_, not null, SlotOutput.Forked) => SlotKind.Branch,
        (_, null, SlotOutput.Continued) => SlotKind.Node,
        (_, null, SlotOutput.Released) => SlotKind.Delayed,
        (_, null, SlotOutput.FannedOut) => SlotKind.Fork,
        (_, null, SlotOutput.Delayed) => SlotKind.Release,
        (_, null, SlotOutput.Suspended or SlotOutput.Held) => SlotKind.Wait,
        (_, null, SlotOutput.Forked) => SlotKind.Join,
        (_, null, SlotOutput.Paused) => SlotKind.Resumed,
        _ => SlotKind.NoOp,
    };

    public static SlotKind Of(AgentControlSweep sweep)
        => sweep.Resume ? SlotKind.SweepResume : sweep.Pass == 1 ? SlotKind.SweepFirstPass : SlotKind.SweepSecondPass;

    public static bool IsSweep(this SlotKind kind) => kind is SlotKind.SweepFirstPass or SlotKind.SweepSecondPass or SlotKind.SweepResume;
}
