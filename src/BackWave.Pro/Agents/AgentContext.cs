namespace BackWave.Pro.Agents;

/// <summary>The context a node runs in: which run, which node execution, and which attempt.</summary>
/// <param name="runId">The run the node belongs to.</param>
/// <param name="executionId">The node execution: the same across every attempt of this node.</param>
/// <param name="attempt">The attempt number, starting at 1.</param>
/// <param name="node">The name of the running node.</param>
/// <param name="cancellationToken">Signaled when the attempt should stop.</param>
public sealed class AgentContext(Guid runId, Guid executionId, int attempt, string node, CancellationToken cancellationToken)
{
    /// <summary>The run the node belongs to.</summary>
    public Guid RunId { get; } = runId;

    /// <summary>The node execution: the same across every attempt of this node.</summary>
    public Guid ExecutionId { get; } = executionId;

    /// <summary>The attempt number, starting at 1.</summary>
    public int Attempt { get; } = attempt;

    /// <summary>The name of the running node.</summary>
    public string Node { get; } = node;

    /// <summary>Signaled when the attempt should stop.</summary>
    public CancellationToken CancellationToken { get; } = cancellationToken;
}
