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
/// <see cref="AgentSignalAttribute"/> record; you never implement it by hand.
/// </summary>
public interface IAgentSignal
{
    /// <summary>The signal's stable name in storage: the key a waiting run waits on.</summary>
    static abstract string SignalName { get; }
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
