using System.Text.Json.Serialization;
using BackWave.Pro.Agents;

namespace BackWave.AotConsumer;

public sealed record Counter(int Value);

[AgentSignal("aot-proceed")]
public sealed partial record Proceed(int Bonus);

[JsonSerializable(typeof(Counter))]
[JsonSerializable(typeof(Proceed))]
public partial class AgentJsonContext : JsonSerializerContext;

[Agent("aot-counter")]
public partial class CountAgent
{
    [AgentNode(Start = true)]
    public NodeResult<Counter> Count(Counter state, AgentContext context)
        => context.Signal<Proceed>() is { } proceed ? Complete(state with { Value = state.Value + proceed.Bonus })
            : state.Value < 3 ? Next.Count(state with { Value = state.Value + 1 })
            : Suspend.For<Proceed>(state);
}
