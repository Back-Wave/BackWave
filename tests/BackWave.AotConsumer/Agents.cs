using System.Text.Json.Serialization;
using BackWave.Pro.Agents;

namespace BackWave.AotConsumer;

public sealed record Counter(int Value);

[JsonSerializable(typeof(Counter))]
public partial class AgentJsonContext : JsonSerializerContext;

[Agent("aot-counter")]
public partial class CountAgent
{
    [AgentNode(Start = true)]
    public NodeResult<Counter> Count(Counter state)
        => state.Value < 3 ? Next.Count(state with { Value = state.Value + 1 }) : Complete(state);
}
