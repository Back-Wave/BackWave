using System.Text.Json;
using BackWave.Storage;

namespace BackWave.Pro.Agents;

/// <summary>How a child run ended, as the node after it reads it: the kind, why, and the final state's bytes and serializer.</summary>
internal sealed record ChildEnd(Guid RunId, ChildEndKind Kind, string Reason, ReadOnlyMemory<byte> State, JsonSerializerOptions? Json);

/// <summary>How a child run ended.</summary>
internal enum ChildEndKind
{
    Completed,
    Failed,
    Cancelled,
}

/// <summary>
/// One run above a child run, as the child's seed records it at its start: the run, its agent, the deployment
/// it started in, the capabilities its agent declared, and its control epoch at start.
/// </summary>
internal sealed record Delegator(Guid RunId, string Definition, string Deployment, IReadOnlyList<string> Capabilities, long StartEpoch);

/// <summary>What a run may do through the runs above it, as pure functions of its chain and the active controls.</summary>
internal static class Delegation
{
    /// <summary>
    /// The capabilities <paramref name="subject"/> may use at dispatch under <paramref name="active"/>: those its
    /// own agent and the agent of every run above it declared, less those the controls take away from it or from
    /// one of those runs. Empty while a cancel or a quarantine applies to it.
    /// </summary>
    public static IReadOnlySet<string> Grants(ControlSubject subject, IEnumerable<ControlRow> active)
        => throw new NotSupportedException("Child runs are not supported yet.");
}
