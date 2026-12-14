namespace BackWave.Pro.Agents;

/// <summary>
/// Marks a <c>partial</c> record as a signal an agent run can wait for. A node waits with the generated
/// <c>Suspend.For&lt;TSignal&gt;(state, timeout)</c>, app code posts one with
/// <see cref="IAgentClient.SignalAsync{TSignal}"/>, and the node reads it with
/// <see cref="AgentContext.Signal{TSignal}"/>. The source generator adds <see cref="IAgentSignal"/> to the
/// record. List the record in an agent's <c>JsonSerializerContext</c>.
/// </summary>
/// <param name="name">
/// The signal's stable name in storage, 1 to 128 characters. A run waits on this name, so renaming the record
/// never changes it.
/// </param>
/// <example>
/// <code>
/// [AgentSignal("approve-scope")]
/// public sealed partial record ApproveScope(bool Approved);
/// </code>
/// </example>
[AttributeUsage(AttributeTargets.Class, Inherited = false)]
public sealed class AgentSignalAttribute(string name) : Attribute
{
    /// <summary>The signal's stable name in storage.</summary>
    public string Name { get; } = name;
}

/// <summary>
/// A signal record whose name the source generator emitted. The generator adds this interface to every
/// <see cref="AgentSignalAttribute"/> record; you never implement it by hand. A name that starts with
/// <c>approval:</c> or <c>child:</c> is reserved: sending or waiting for such a signal throws.
/// </summary>
public interface IAgentSignal
{
    /// <summary>The signal's stable name in storage: the key a waiting run waits on.</summary>
    static abstract string SignalName { get; }
}

/// <summary>The names BackWave Agents keeps for its own signals: the answers to approvals and the ends of child runs.</summary>
internal static class ReservedSignalNames
{
    private static readonly string[] Prefixes = [Approvals.KeyPrefix, ChildReports.KeyPrefix];

    /// <summary>The reserved prefix that <paramref name="name"/> starts with, or null when it starts with none.</summary>
    public static string? PrefixOf(string name) => Prefixes.FirstOrDefault(prefix => name.StartsWith(prefix, StringComparison.Ordinal));

    /// <summary>
    /// Why <typeparamref name="TSignal"/> cannot be sent or waited for, or null when its name is not reserved. A
    /// waiting slot reads a signal under a reserved name as an approval or a child's end, without the sender check.
    /// </summary>
    public static string? Refusal<TSignal>()
        where TSignal : IAgentSignal
        => PrefixOf(TSignal.SignalName) is { } prefix
            ? $"Signal {typeof(TSignal).Name} is named '{TSignal.SignalName}', and a name that starts with '{prefix}' is reserved for BackWave Agents' own signals."
            : null;
}

/// <summary>What a woken node gets: the signal it waited for, or the timeout.</summary>
internal abstract record AgentWake
{
    private AgentWake()
    {
    }

    public sealed record Signal(string WaitKey, ReadOnlyMemory<byte> Payload) : AgentWake;

    public sealed record TimedOut : AgentWake;
}
