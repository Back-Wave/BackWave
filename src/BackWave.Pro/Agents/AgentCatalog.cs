using System.Security.Cryptography;
using System.Text.Json.Serialization.Metadata;
using BackWave.Storage;

namespace BackWave.Pro.Agents;

/// <summary>The registered agents of this host, by name and by class, with the host's deployment and slot queue.</summary>
internal sealed class AgentCatalog
{
    private readonly Dictionary<string, RegisteredAgent> _byName;
    private readonly Dictionary<Type, RegisteredAgent> _byType;

    public AgentCatalog(
        string deployment, string queue, IReadOnlyList<(Type AgentType, RegisteredAgent Agent)> agents,
        Func<AgentSignalRequest, CancellationToken, ValueTask<bool>>? checkSignal = null, AgentControlGates? controls = null)
    {
        CheckSignal = checkSignal;
        Controls = controls ?? new AgentControlGates();
        RequireIndexValue(deployment, "The deployment id");
        Deployment = deployment;
        Queue = queue;
        _byName = new(StringComparer.Ordinal);
        _byType = [];
        foreach (var (type, agent) in agents)
        {
            RequireIndexValue(agent.Definition.Name, "The agent name");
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

    public Func<AgentSignalRequest, CancellationToken, ValueTask<bool>>? CheckSignal { get; }

    public AgentControlGates Controls { get; }

    /// <summary>The serializer of <typeparamref name="TSignal"/> from the first registered agent whose context lists it.</summary>
    public JsonTypeInfo<TSignal> SignalTypeInfo<TSignal>() where TSignal : IAgentSignal
        => _byName.Values.Select(agent => agent.FindSignalTypeInfo<TSignal>()).FirstOrDefault(info => info is not null)
           ?? throw new InvalidOperationException(
               $"No registered agent lists signal {typeof(TSignal).Name} in its JsonSerializerContext. Add [JsonSerializable(typeof({typeof(TSignal).Name}))] to the context of the agent that waits for it.");

    public RegisteredAgent Find(string name) => _byName.TryGetValue(name, out var agent)
        ? agent
        : throw new InvalidOperationException($"No agent named '{name}' is registered in this host. Register it with UseAgents.");

    public RegisteredAgent<TState> Find<TAgent, TState>() where TAgent : IAgent<TState>
        => _byType.GetValueOrDefault(typeof(TAgent)) as RegisteredAgent<TState>
           ?? throw new InvalidOperationException($"Agent {typeof(TAgent).Name} is not registered. Add it with UseAgents(a => a.Add<{typeof(TAgent).Name}>(...)).");

    public static bool HasCapabilities(IJobStore store) => store is IStateBlobStore and IRunIndexStore and ISignalInboxStore and IAgentControlStore;

    public static InvalidOperationException MissingCapability(IJobStore store)
    {
        string?[] missing =
        [
            store is IStateBlobStore ? null : nameof(IStateBlobStore),
            store is IRunIndexStore ? null : nameof(IRunIndexStore),
            store is ISignalInboxStore ? null : nameof(ISignalInboxStore),
            store is IAgentControlStore ? null : nameof(IAgentControlStore),
        ];
        return new(
            $"BackWave Agents needs a store that keeps state blobs, indexes runs, keeps a signal inbox, and keeps controls, and {store.GetType().Name} does not " +
            $"implement {string.Join(" or ", missing.OfType<string>())}. Use a store that implements all four.");
    }

    private static void RequireIndexValue(string value, string what)
    {
        if (!ScopeAttributes.IsValue(value))
        {
            throw new InvalidOperationException(
                $"{what} '{value}' cannot index a run. It must be 1 to {ScopeAttributes.MaxValueLength} visible ASCII characters, with no space.");
        }
    }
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
