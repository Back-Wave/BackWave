using System.Security.Cryptography;
using BackWave.Storage;

namespace BackWave.Pro.Agents;

/// <summary>The registered agents of this host, by name and by class, with the host's deployment and slot queue.</summary>
internal sealed class AgentCatalog
{
    private readonly Dictionary<string, RegisteredAgent> _byName;
    private readonly Dictionary<Type, RegisteredAgent> _byType;

    public AgentCatalog(
        string deployment, string queue, IReadOnlyList<(Type AgentType, RegisteredAgent Agent)> agents, TimeSpan signalRetention,
        Func<AgentSignalRequest, CancellationToken, ValueTask<bool>>? checkSignal = null, AgentControlGates? controls = null,
        TimeSpan? governanceAuditRetention = null, IReadOnlyList<string>? exporterIds = null, AgentGovernanceSettings? governance = null)
    {
        ExporterIds = exporterIds ?? [];
        Governance = governance ?? AgentGovernanceSettings.None;
        GovernanceAuditRetention = governanceAuditRetention;
        CheckSignal = checkSignal;
        SignalRetention = signalRetention;
        Controls = controls ?? new AgentControlGates();
        RequireIndexValue(deployment, "The deployment id");
        Deployment = deployment;
        Queue = queue;
        _byName = new(StringComparer.Ordinal);
        _byType = [];
        foreach (var (type, agent) in agents)
        {
            RequireIndexValue(agent.Definition.Name, "The agent name");
            foreach (var capability in agent.Definition.Capabilities)
            {
                RequireIndexValue(capability, $"A capability of agent '{agent.Definition.Name}',");
            }
            if (!_byName.TryAdd(agent.Definition.Name, agent))
            {
                throw new InvalidOperationException(
                    $"Two agents are named '{agent.Definition.Name}'. An agent name must be unique in a host.");
            }
            _byType.Add(type, agent);
        }
        foreach (var (_, agent) in agents)
        {
            foreach (var (position, child) in agent.Definition.Children)
            {
                if (!_byType.ContainsKey(child))
                {
                    throw new InvalidOperationException(
                        $"Agent '{agent.Definition.Name}' starts a child run of {child.Name} at position '{position}', but {child.Name} is not registered. " +
                        $"Add it in the same UseAgents call: a.Add<{child.Name}>(...).");
                }
            }
        }
    }

    public string Deployment { get; }

    public IEnumerable<string> AgentNames => _byName.Keys;

    public string Queue { get; }

    public Func<AgentSignalRequest, CancellationToken, ValueTask<bool>>? CheckSignal { get; }

    public AgentControlGates Controls { get; }

    public TimeSpan SignalRetention { get; }

    public TimeSpan? GovernanceAuditRetention { get; }

    public IReadOnlyList<string> ExporterIds { get; }

    public AgentGovernanceSettings Governance { get; }

    /// <summary>How many times one execution's lineage may be rerun.</summary>
    public int MaxReruns { get; init; } = 3;

    public AgentRunMarks Marks { get; } = new();

    public RegisteredAgent Find(string name) => _byName.TryGetValue(name, out var agent)
        ? agent
        : throw new InvalidOperationException($"No agent named '{name}' is registered in this host. Register it with UseAgents.");

    public RegisteredAgent<TState> Find<TAgent, TState>() where TAgent : IAgent<TState>
        => _byType.GetValueOrDefault(typeof(TAgent)) as RegisteredAgent<TState>
           ?? throw new InvalidOperationException($"Agent {typeof(TAgent).Name} is not registered. Add it with UseAgents(a => a.Add<{typeof(TAgent).Name}>(...)).");

    public RegisteredAgent? FindOrDefault(string name) => _byName.GetValueOrDefault(name);

    /// <summary>The agent registered for class <paramref name="type"/>, or null when none is.</summary>
    public RegisteredAgent? Find(Type type) => _byType.GetValueOrDefault(type);

    public static bool HasCapabilities(IJobStore store)
        => store is IStateBlobStore and IRunIndexStore and ISignalInboxStore and IAgentControlStore and IGovernanceAuditStore and IBudgetStore
            and IRunContinuationStore and IAgentRunSummaryStore;

    public static InvalidOperationException MissingCapability(IJobStore store)
    {
        string?[] missing =
        [
            store is IStateBlobStore ? null : nameof(IStateBlobStore),
            store is IRunIndexStore ? null : nameof(IRunIndexStore),
            store is ISignalInboxStore ? null : nameof(ISignalInboxStore),
            store is IAgentControlStore ? null : nameof(IAgentControlStore),
            store is IGovernanceAuditStore ? null : nameof(IGovernanceAuditStore),
            store is IBudgetStore ? null : nameof(IBudgetStore),
            store is IRunContinuationStore ? null : nameof(IRunContinuationStore),
            store is IAgentRunSummaryStore ? null : nameof(IAgentRunSummaryStore),
        ];
        return new(
            $"BackWave Agents needs a store that keeps state blobs, indexes runs, keeps a signal inbox, keeps controls, keeps a governance audit trail, " +
            $"keeps budgets, continues runs, and keeps run summaries, and {store.GetType().Name} does not implement {string.Join(" or ", missing.OfType<string>())}. " +
            "Use a store that implements all eight.");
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

/// <summary>Mints the random identities of a new run and of each signal. Tests replace it to make a run predictable.</summary>
internal interface IAgentEntropy
{
    Guid NewRunId();

    Guid NewRootSlotId();

    byte[] NewRunKey();

    Guid NewSignalId();
}

internal sealed class RandomAgentEntropy : IAgentEntropy
{
    public Guid NewRunId() => Guid.NewGuid();

    public Guid NewRootSlotId() => Guid.NewGuid();

    public byte[] NewRunKey() => RandomNumberGenerator.GetBytes(32);

    public Guid NewSignalId() => Guid.NewGuid();
}
