using System.Text.Json.Serialization;
using BackWave.Pro.Agents;

namespace BackWave.AotConsumer;

public sealed record Errand(string Order, List<string> Log, int Bonus = 0, string? Receipt = null, string? ChildReceipt = null)
{
    public Errand With(string mark) => this with { Log = [.. Log, mark] };
}

public sealed class PrepareNode : IAgentStep<Errand>
{
    public ValueTask<Errand> RunAsync(Errand state, AgentContext context) => ValueTask.FromResult(state.With("prepare"));
}

public sealed class RemindNode : IAgentStep<Errand>
{
    public ValueTask<Errand> RunAsync(Errand state, AgentContext context) => ValueTask.FromResult(state.With("remind"));
}

public sealed class FinishNode : IAgentStep<Errand>
{
    public ValueTask<Errand> RunAsync(Errand state, AgentContext context) => ValueTask.FromResult(state.With("finish"));
}

[JsonSerializable(typeof(Errand))]
[JsonSerializable(typeof(Proceed))]
[JsonSerializable(typeof(Pay))]
[JsonSerializable(typeof(PayReceipt))]
public partial class ErrandJsonContext : JsonSerializerContext;

public sealed class ErrandGraph : IAgent<Errand>
{
    public static readonly TimeSpan Patience = TimeSpan.FromHours(1);

    public static AgentDefinition Definition { get; } = AgentGraph<Errand>
        .Create("aot-errand")
        .Requires("aot.pay")
        .Then<PrepareNode>()
        .Delay(TimeSpan.FromMinutes(5))
        .WaitFor<Proceed>(
            timeout: Patience,
            onSignal: (s, proceed) => s.With("proceed") with { Bonus = proceed.Bonus },
            onTimeout: late => late.Then<RemindNode>())
        .Propose<Pay, PayReceipt>(
            s => new Pay(s.Order, 100 + s.Bonus),
            onOutcome: (s, outcome) => s with { Receipt = outcome is EffectOutcome<PayReceipt>.Succeeded paid ? paid.Result.Id : "unpaid" })
        .Child<PayAgent, Payment>(
            start: s => new Payment($"{s.Order}-child", 50, null),
            onEnd: (s, child) => s with { ChildReceipt = child is ChildOutcome<Payment>.Completed done ? done.State.Receipt : "no child receipt" })
        .Then<FinishNode>()
        .Build();
}
