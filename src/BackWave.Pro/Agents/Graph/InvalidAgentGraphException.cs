namespace BackWave.Pro.Agents;

/// <summary>
/// <see cref="AgentGraph{TState}.Build"/> found problems in a graph, such as two positions with one id or an
/// empty branch arm. <see cref="Problems"/> lists every one, each a sentence that states the rule it breaks or how to fix it,
/// and the message lists them too.
/// </summary>
public sealed class InvalidAgentGraphException : InvalidOperationException
{
    internal InvalidAgentGraphException(string agent, IReadOnlyList<string> problems)
        : base(Format(agent, problems))
    {
        Agent = agent;
        Problems = problems;
    }

    /// <summary>The name the graph was created with.</summary>
    public string Agent { get; }

    /// <summary>Every problem found, each one sentence.</summary>
    public IReadOnlyList<string> Problems { get; }

    private static string Format(string agent, IReadOnlyList<string> problems)
        => $"The graph of agent '{agent}' has {problems.Count} {(problems.Count == 1 ? "problem" : "problems")}:"
            + string.Concat(problems.Select(problem => $"{Environment.NewLine}- {problem}"));
}
