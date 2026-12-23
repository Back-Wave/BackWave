using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using BackWave.Pro.Agents;

namespace BackWave.Agents.Simulation.Harness;

/// <summary>
/// The model and tool calls of the sim agents. Each answers the value the Fault Map scripts for it, after its
/// latency on the virtual clock, and honors the handler's cancellation.
/// </summary>
internal sealed class ScriptedCalls(AgentSimulation simulation)
{
    public Task<int> CallAsync(AgentContext context, string kind) => simulation.CallAsync(context, kind);
}

/// <summary>The external ledger: one row per node run, written by the node itself.</summary>
internal sealed class RunLedger(AgentSimulation simulation, SimEntropy entropy)
{
    public void Ran<TState>(AgentContext context, JsonTypeInfo<TState> type, TState state, string? signal = null)
        => simulation.Ran(context, Address(context, type, state), signal, null);

    /// <summary>A join's row: its input, and how each branch it joins ended, with a completed branch's state by address.</summary>
    public void Joined<TState>(AgentContext context, JsonTypeInfo<TState> type, TState state, IReadOnlyDictionary<string, BranchOutcome<TState>> branches)
        => simulation.Ran(context, Address(context, type, state), null, string.Join(';', branches.OrderBy(b => b.Key, StringComparer.Ordinal).Select(b => b.Value switch
        {
            BranchOutcome<TState>.Completed completed => $"{b.Key}=completed:{Address(context, type, completed.State)}",
            BranchOutcome<TState>.Failed => $"{b.Key}=failed",
            _ => $"{b.Key}=skipped",
        })));

    private string Address<TState>(AgentContext context, JsonTypeInfo<TState> type, TState state)
        => Convert.ToHexString(StateAddress.Of(entropy.RunKeyOf(context.RunId), JsonSerializer.SerializeToUtf8Bytes(state, type)).Bytes.Span);
}

/// <summary>Run ids, root slot ids, run keys, and signal ids derived from the seed and a counter, so every replay mints the same ones.</summary>
internal sealed class SimEntropy(ulong seed) : IAgentEntropy
{
    private static readonly Guid Namespace = Guid.Parse("6d1b0a52-3a0e-4d8e-9c1f-0326a9e17000");

    private readonly List<Guid> _runs = [];
    private readonly List<Guid> _roots = [];
    private readonly List<byte[]> _keys = [];
    private int _signals;

    public IReadOnlyList<Guid> Runs => _runs;

    public IReadOnlyList<Guid> Roots => _roots;

    public Guid NewRunId() => Mint(_runs, "run");

    public Guid NewRootSlotId() => Mint(_roots, "root");

    public byte[] NewRunKey()
    {
        var key = SHA256.HashData(Encoding.UTF8.GetBytes($"{seed}/key/{_keys.Count}"));
        _keys.Add(key);
        return key;
    }

    public Guid NewSignalId() => LineageIds.Derive(Namespace, $"{seed}/signal/{_signals++}");

    public byte[] RunKeyOf(Guid runId) => _keys[_runs.IndexOf(runId)];

    private Guid Mint(List<Guid> minted, string kind)
    {
        var id = LineageIds.Derive(Namespace, $"{seed}/{kind}/{minted.Count}");
        minted.Add(id);
        return id;
    }
}
