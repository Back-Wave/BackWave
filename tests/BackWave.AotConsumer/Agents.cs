using System.Text.Json.Serialization;
using BackWave.Pro.Agents;

namespace BackWave.AotConsumer;

public sealed record Counter(int Value);

[AgentSignal("aot-proceed")]
public sealed partial record Proceed(int Bonus);

public sealed record Payment(string Order, int Cents, string? Receipt);

public sealed record PayReceipt(string Id);

[Effect("aot.pay", Requires = ["aot.pay"])]
public sealed partial record Pay(string Order, int Cents) : IEffect<PayReceipt>;

[JsonSerializable(typeof(Counter))]
[JsonSerializable(typeof(Proceed))]
[JsonSerializable(typeof(Payment))]
[JsonSerializable(typeof(Pay))]
[JsonSerializable(typeof(PayReceipt))]
[JsonSerializable(typeof(Ticket))]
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

public sealed class PayHandler : IEffectHandler<Pay, PayReceipt>
{
    public ValueTask<PayReceipt> DispatchAsync(Pay effect, EffectContext context, CancellationToken cancellationToken)
        => ValueTask.FromResult(new PayReceipt(context.IdempotencyKey));
}

[Agent("aot-payer", Requires = ["aot.pay"])]
public partial class PayAgent
{
    [AgentNode(Start = true)]
    public NodeResult<Payment> Propose(Payment state) => Effect(state, new Pay(state.Order, state.Cents), then: Next.Settle);

    [AgentNode]
    public NodeResult<Payment> Settle(Payment state, AgentContext context)
        => context.Outcome<PayReceipt>() is EffectOutcome<PayReceipt>.Succeeded paid ? Complete(state with { Receipt = paid.Result.Id }) : Fail("not paid");
}

public sealed record Ticket(string Text, bool Urgent, List<string> Log);

public sealed class TriageNode : IAgentStep<Ticket>
{
    public ValueTask<Ticket> RunAsync(Ticket state, AgentContext context)
        => ValueTask.FromResult(state with { Urgent = state.Text.Contains("down"), Log = [.. state.Log, "triage"] });
}

public sealed class PageNode : IAgentStep<Ticket>
{
    public ValueTask<Ticket> RunAsync(Ticket state, AgentContext context) => ValueTask.FromResult(state with { Log = [.. state.Log, "page"] });
}

public sealed class CloseNode : IAgentStep<Ticket>
{
    public ValueTask<Ticket> RunAsync(Ticket state, AgentContext context) => ValueTask.FromResult(state with { Log = [.. state.Log, "close"] });
}

/// <summary>An agent written as a graph: its steps resolve from DI, and its branch routes over the committed state.</summary>
public sealed class TicketGraph : IAgent<Ticket>
{
    public static AgentDefinition Definition { get; } = AgentGraph<Ticket>
        .Create("aot-ticket")
        .Then<TriageNode>()
        .Branch(branch => branch
            .When(t => t.Urgent)
                .Then<PageNode>())
        .Then<CloseNode>()
        .Build();
}
