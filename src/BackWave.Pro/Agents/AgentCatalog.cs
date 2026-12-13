using System.Security.Cryptography;
using BackWave.Storage;

namespace BackWave.Pro.Agents;

/// <summary>The registered agents of this host, by name and by class, with the host's deployment and slot queue.</summary>
internal sealed class AgentCatalog
{
    private readonly Dictionary<string, RegisteredAgent> _byName;
    private readonly Dictionary<Type, RegisteredAgent> _byType;

    public AgentCatalog(string deployment, string queue, IReadOnlyList<(Type AgentType, RegisteredAgent Agent)> agents)
    {
        Deployment = deployment;
        Queue = queue;
        _byName = new(StringComparer.Ordinal);
        _byType = [];
        foreach (var (type, agent) in agents)
        {
            if (!_byName.TryAdd(agent.Definition.Name, agent))
            {
                throw new InvalidOperationException(
                    $"Two agents are named '{agent.Definition.Name}'. An agent name must be unique in a host.");
            }
            _byType.Add(type, agent);
        }
    }

    public string Deployment { get; }

    public string Queue { get; }

    public RegisteredAgent Find(string name) => _byName.TryGetValue(name, out var agent)
        ? agent
        : throw new InvalidOperationException($"No agent named '{name}' is registered in this host. Register it with UseAgents.");

    public RegisteredAgent<TState> Find<TAgent, TState>() where TAgent : IAgent<TState>
        => _byType.GetValueOrDefault(typeof(TAgent)) as RegisteredAgent<TState>
           ?? throw new InvalidOperationException($"Agent {typeof(TAgent).Name} is not registered. Add it with UseAgents(a => a.Add<{typeof(TAgent).Name}>(...)).");

    public static InvalidOperationException MissingCapability(IJobStore store) => new(
        $"BackWave Agents needs a store that keeps state blobs, and {store.GetType().Name} does not. " +
        $"Use a store that implements {nameof(IStateBlobStore)}.");
}

/// <summary>Mints the random identities of a new run. Tests replace it to make a run predictable.</summary>
internal interface IAgentEntropy
{
    Guid NewRunId();

    Guid NewRootSlotId();

    byte[] NewRunKey();
}

internal sealed class RandomAgentEntropy : IAgentEntropy
{
    public Guid NewRunId() => Guid.NewGuid();

    public Guid NewRootSlotId() => Guid.NewGuid();

    public byte[] NewRunKey() => RandomNumberGenerator.GetBytes(32);
}
