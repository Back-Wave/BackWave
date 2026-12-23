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
[JsonSerializable(typeof(Research))]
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

public sealed record Research(string Topic, List<string> Findings, List<string> Log);

public sealed class PlanNode : IAgentStep<Research>
{
    public ValueTask<Research> RunAsync(Research state, AgentContext context) => ValueTask.FromResult(state with { Log = [.. state.Log, "plan"] });
}

public sealed class SearchWebNode : IAgentStep<Research>
{
    public ValueTask<Research> RunAsync(Research state, AgentContext context) => ValueTask.FromResult(state with { Findings = ["web"] });
}

public sealed class SearchDocumentsNode : IAgentStep<Research>
{
    public ValueTask<Research> RunAsync(Research state, AgentContext context) => ValueTask.FromResult(state with { Findings = ["documents"] });
}

public sealed class SearchDatabaseNode : IAgentStep<Research>
{
    public ValueTask<Research> RunAsync(Research state, AgentContext context) => ValueTask.FromResult(state with { Findings = ["database"] });
}

public sealed class MergeFindingsNode : IAgentJoin<Research>
{
    public ValueTask<Research> JoinAsync(Research state, IReadOnlyDictionary<string, BranchOutcome<Research>> branches, AgentContext context)
        => ValueTask.FromResult(state with
        {
            Findings = [.. branches.Values.OfType<BranchOutcome<Research>.Completed>().SelectMany(b => b.State.Findings).Order(StringComparer.Ordinal)],
            Log = [.. state.Log, "merge"],
        });
}

public sealed class EvaluateNode : IAgentStep<Research>
{
    public ValueTask<Research> RunAsync(Research state, AgentContext context) => ValueTask.FromResult(state with { Log = [.. state.Log, "evaluate"] });
}

public sealed class GenerateReportNode : IAgentStep<Research>
{
    public ValueTask<Research> RunAsync(Research state, AgentContext context) => ValueTask.FromResult(state with { Log = [.. state.Log, "report"] });
}

public sealed class ResearchGraph : IAgent<Research>
{
    public static AgentDefinition Definition { get; } = AgentGraph<Research>
        .Create("aot-research")
        .Then<PlanNode>()
        .Parallel(parallel => parallel
            .Branch<SearchWebNode>()
            .Branch<SearchDocumentsNode>()
            .Branch<SearchDatabaseNode>()
            .Join<MergeFindingsNode>())
        .Then<EvaluateNode>()
        .Then<GenerateReportNode>()
        .Build();
}

/// <summary>An agent class that a graph includes: it routes by its own code, and its Complete goes on with the graph.</summary>
[Agent("aot-escalation")]
public partial class EscalationAgent
{
    [AgentNode(Start = true)]
    public NodeResult<Ticket> Assess(Ticket state)
        => state.Urgent ? Next.Escalate(state with { Log = [.. state.Log, "assess"] }) : Complete(state with { Log = [.. state.Log, "assess"] });

    [AgentNode]
    public NodeResult<Ticket> Escalate(Ticket state) => Complete(state with { Log = [.. state.Log, "escalate"] });
}

public static class TicketFragments
{
    public static readonly AgentFragment<Ticket> Intake = AgentFragment<Ticket>.Create("intake", f => f
        .Then<TriageNode>()
        .Branch(branch => branch
            .When(t => t.Urgent)
                .Then<PageNode>()));
}

/// <summary>A graph that uses a fragment under its prefix and includes an agent class under another.</summary>
public sealed class EscalatingTicketGraph : IAgent<Ticket>
{
    public static AgentDefinition Definition { get; } = AgentGraph<Ticket>
        .Create("aot-escalating-ticket")
        .Use(TicketFragments.Intake)
        .Include<EscalationAgent>("escalation")
        .Then<CloseNode>()
        .Build();
}
