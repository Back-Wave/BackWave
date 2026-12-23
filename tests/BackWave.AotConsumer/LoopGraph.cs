using System.Text.Json.Serialization;
using BackWave.Pro.Agents;

namespace BackWave.AotConsumer;

public sealed record Parcel(string Order, int? DeliveredAt, int Checks = 0, bool Delivered = false);

public sealed class CheckParcelNode : IAgentStep<Parcel>
{
    public ValueTask<Parcel> RunAsync(Parcel state, AgentContext context)
        => ValueTask.FromResult(state with { Checks = state.Checks + 1, Delivered = state.Checks + 1 == state.DeliveredAt });
}

[JsonSerializable(typeof(Parcel))]
public partial class ParcelJsonContext : JsonSerializerContext;

public sealed class ParcelWatchGraph : IAgent<Parcel>
{
    public const int Checks = 4;

    public static readonly TimeSpan Interval = TimeSpan.FromMinutes(1);

    public static AgentDefinition Definition { get; } = AgentGraph<Parcel>
        .Create("aot-parcel-watch")
        .Repeat(poll => poll
            .Then<CheckParcelNode>()
            .Until(s => s.Delivered)
            .MaxIterations(Checks)
            .Every(Interval))
        .Branch(branch => branch
            .When(s => !s.Delivered)
                .Fail(s => $"parcel {s.Order} was not delivered"))
        .Build();
}
