namespace BackWave.Pro.Agents;

/// <summary>
/// The stored state of an agent run does not match its address: the bytes were changed after they were
/// written, or another writer put different bytes at the address. The run does not read the state.
/// </summary>
public sealed class AgentStateIntegrityException : Exception
{
    /// <summary>Creates the exception for the run and the state address that failed the check.</summary>
    /// <param name="runId">The run whose state failed the check.</param>
    /// <param name="address">The hex address of the state.</param>
    public AgentStateIntegrityException(Guid runId, string address)
        : base($"The state at address {address} of agent run {runId} does not match its address. " +
               "The stored bytes were changed, so the run will not use them.")
    {
        RunId = runId;
        Address = address;
    }

    /// <summary>The run whose state failed the check.</summary>
    public Guid RunId { get; }

    /// <summary>The hex address of the state.</summary>
    public string Address { get; }
}
