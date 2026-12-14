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

/// <summary>Fans out to four branches that each end at once, then counts from its state's count to its limit in the join.</summary>
[Agent("fan-counter")]
public partial class FanCounterAgent
{
    [AgentNode(Start = true)]
    public NodeResult<CountState> Spread(CountState state)
        => FanOut(Next.Count(state), ("a", Next.Leaf(state)), ("b", Next.Leaf(state)), ("c", Next.Leaf(state)), ("d", Next.Leaf(state)));

    [AgentNode]
    public NodeResult<CountState> Leaf(CountState state) => Complete(state);

    [AgentNode]
    public NodeResult<CountState> Count(CountState state)
        => state.Count < state.Limit ? Next.Count(state with { Count = state.Count + 1 }) : Complete(state);
}
