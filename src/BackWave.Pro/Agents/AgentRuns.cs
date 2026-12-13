using BackWave.Storage;

namespace BackWave.Pro.Agents;

/// <summary>The decisions of an agent run, as pure functions of committed data.</summary>
internal static class AgentRuns
{
    /// <summary>
    /// The node a slot runs and the state it reads: the start node for the root, else the parent's committed
    /// route. Null when the parent's committed output ended the run: a stale attempt of the parent continued
    /// and appended this slot, then a retry ended the run, so this slot does nothing.
    /// </summary>
    public static (string Node, StateAddress State)? Resolve(AgentSlot slot, AgentSeed seed, string startNode, SlotOutput? parentOutput)
        => (slot.Parent, parentOutput) switch
        {
            (null, _) => (startNode, seed.Input),
            (_, SlotOutput.Continued continued) => (continued.Next, continued.State),
            (_, SlotOutput.Completed or SlotOutput.Failed) => null,
            (var parent, _) => throw new InvalidOperationException(
                $"Agent run {seed.RunId}: slot parent {parent} committed no route to continue from."),
        };

    /// <summary>The output a slot commits for <paramref name="step"/>, given where the new state, if any, was put.</summary>
    public static SlotOutput Output(string node, StateAddress input, NodeStep step, StateAddress? written) => step switch
    {
        NodeStep.Continue c => new SlotOutput.Continued(node, c.Next, written!.Value),
        NodeStep.Complete => new SlotOutput.Completed(node, written!.Value),
        NodeStep.Fail f => new SlotOutput.Failed(node, input, f.Reason),
        _ => throw new InvalidOperationException($"Unknown node step {step.GetType().Name}."),
    };

    /// <summary>The successor a continuing slot appends: due now, gated on this slot's success, with a lineage id.</summary>
    public static NewJob Successor(Guid slotId, ReadOnlySpan<byte> rawSeed, string queue, JobTags tags, DateTimeOffset now)
        => new(LineageIds.Derive(slotId, LineageIds.Next), AgentSlot.WireName, AgentSlot.Payload(slotId, rawSeed), queue, now)
        {
            Parents = [slotId],
            Mode = DependencyMode.OnSuccess,
            Tags = tags,
        };

    /// <summary>The run's index rows: its scope attributes and the reserved keys that find it by run, deployment, and definition.</summary>
    public static IReadOnlyList<RunAttribute> IndexRows(AgentSeed seed)
        =>
        [
            .. seed.Attributes.Select(pair => new RunAttribute(pair.Key, pair.Value)),
            new(ReservedKeys.Run, seed.RunId.ToString("D")),
            new(ReservedKeys.Deployment, seed.Deployment),
            new(ReservedKeys.Definition, seed.Definition),
        ];

    /// <summary>The Keyed Tags every slot of the run carries: its scope attributes, for display only.</summary>
    public static JobTags Tags(AgentSeed seed) => JobTags.From(seed.Attributes.Select(pair => JobTag.Keyed(pair.Key, pair.Value)));

    /// <summary>
    /// The run's status from its chain of slots, root first, each with its committed output when it has one.
    /// A slot's successor counts only when the slot's committed output carries the run on, so a successor
    /// that a stale attempt appended is ignored. The Core workflow status is never read.
    /// </summary>
    public static RunProjection Project(AgentSeed seed, string startNode, IReadOnlyList<(JobRecord Slot, SlotOutput? Output)> chain)
    {
        var history = new List<AgentNodeExecution>(chain.Count);
        var state = seed.Input;
        var next = startNode;
        foreach (var (slot, output) in chain)
        {
            history.Add(new AgentNodeExecution(slot.JobId, output?.Node ?? next));
            if (output is SlotOutput.Completed completed)
            {
                state = completed.State;
            }
            if (output is not SlotOutput.Continued continued)
            {
                break;
            }
            state = continued.State;
            next = continued.Next;
        }

        var (last, lastOutput) = chain[history.Count - 1];
        var (status, reason) = (last.State, lastOutput) switch
        {
            (JobState.Succeeded, SlotOutput.Completed) => (AgentRunStatus.Completed, null),
            (JobState.Succeeded, SlotOutput.Failed f) => (AgentRunStatus.Failed, f.Reason),
            (JobState.DeadLettered or JobState.Quarantined, _) => (AgentRunStatus.Failed,
                $"Node '{history[^1].Node}' ended {last.State}: {last.TerminalCause}"),
            (JobState.Cancelled, _) => (AgentRunStatus.Cancelled, (string?)null),
            _ => (AgentRunStatus.Running, null),
        };
        return new RunProjection(status, reason, state, history);
    }
}

/// <summary>The run index keys BackWave writes at run start. They start with <c>$</c>, so no scope attribute can collide.</summary>
internal static class ReservedKeys
{
    public const string Run = "$run";

    public const string Deployment = "$deployment";

    public const string Definition = "$definition";
}

internal sealed record RunProjection(
    AgentRunStatus Status, string? FailureReason, StateAddress State, IReadOnlyList<AgentNodeExecution> History);
