using BackWave.Pro.Agents;

namespace BackWave.PackageConsumer;

public sealed record Counter(int Value);

[Agent("package-check-counter")]
public partial class CountAgent
{
    [AgentNode(Start = true)]
    public NodeResult<Counter> Count(Counter state)
        => state.Value < 3 ? Next.Count(state with { Value = state.Value + 1 }) : Complete(state);
}
