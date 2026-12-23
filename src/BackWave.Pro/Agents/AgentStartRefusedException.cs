namespace BackWave.Pro.Agents;

/// <summary>An active control refused to start a run. Nothing of the run is stored.</summary>
public sealed class AgentStartRefusedException : Exception
{
    /// <summary>Creates the exception for the agent and the decision that refused it.</summary>
    /// <param name="agent">The agent that was to start.</param>
    /// <param name="decision">The control decision at the start.</param>
    public AgentStartRefusedException(string agent, AgentControlDecision decision)
        : base($"A {decision.Mode} control refuses to start a run of agent '{agent}': {string.Join("; ", decision.Reasons)}")
    {
        Agent = agent;
        Decision = decision;
    }

    /// <summary>The agent that was to start.</summary>
    public string Agent { get; }

    /// <summary>The control decision at the start: the mode, and one reason per control that refused it.</summary>
    public AgentControlDecision Decision { get; }
}
