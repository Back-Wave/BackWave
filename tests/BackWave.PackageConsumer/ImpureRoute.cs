using BackWave.Pro.Agents;

namespace BackWave.PackageConsumer;

public static class Routes
{
    public static void Take([AgentRoute] Func<Counter, bool> route)
    {
    }

    public static void Impure(int limit) => Take(state => state.Value < limit);
}
