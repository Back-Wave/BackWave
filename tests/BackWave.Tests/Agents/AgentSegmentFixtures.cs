using System.Text.Json.Serialization;
using BackWave.Pro.Agents;

namespace BackWave.Tests.Agents;

public sealed record CountState(int Count, int Limit);

[JsonSerializable(typeof(CountState))]
public partial class SegmentTestJson : JsonSerializerContext;

/// <summary>A hook a test sets to look at the store from inside a node, with the run and the count the node is at.</summary>
public sealed class SegmentProbe
{
    public Func<Guid, int, Task> OnNode { get; set; } = (_, _) => Task.CompletedTask;
}

/// <summary>Counts from its state's count to its limit, one node execution per number.</summary>
[Agent("counter")]
public partial class CounterAgent(SegmentProbe probe)
{
    [AgentNode(Start = true)]
    public async ValueTask<NodeResult<CountState>> Count(CountState state, AgentContext context)
    {
        await probe.OnNode(context.RunId, state.Count);
        return state.Count < state.Limit ? Next.Count(state with { Count = state.Count + 1 }) : Complete(state);
    }
}
