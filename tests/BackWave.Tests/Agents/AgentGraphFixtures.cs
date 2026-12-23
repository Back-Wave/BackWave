using System.Text.Json.Serialization;
using BackWave.Pro.Agents;

namespace BackWave.Tests.Agents;

public enum Severity
{
    Low,
    Outage,
    Spam,
}

public sealed record SupportState(string Ticket, Severity Severity, List<string> Trail)
{
    /// <summary>Set by <see cref="FlagNode"/>. The serializer skips it, so the stored state never holds it.</summary>
    [JsonIgnore]
    public bool Flagged { get; init; }

    public SupportState With(string mark) => this with { Trail = [.. Trail, mark] };
}

[JsonSerializable(typeof(SupportState))]
public partial class GraphTestJson : JsonSerializerContext;

public sealed class AnalyzeTicketNode(NodeLog log) : IAgentStep<SupportState>
{
    public ValueTask<SupportState> RunAsync(SupportState state, AgentContext context)
    {
        log.Ran(context);
        var severity = state.Ticket.Contains("outage", StringComparison.Ordinal) ? Severity.Outage
            : state.Ticket.Contains("spam", StringComparison.Ordinal) ? Severity.Spam
            : Severity.Low;
        return ValueTask.FromResult(state.With("analyze") with { Severity = severity });
    }
}

public sealed class PageOnCallNode(NodeLog log) : IAgentStep<SupportState>
{
    public ValueTask<SupportState> RunAsync(SupportState state, AgentContext context)
    {
        log.Ran(context);
        return ValueTask.FromResult(state.With("page"));
    }
}

public sealed class DraftResponseNode(NodeLog log) : IAgentStep<SupportState>
{
    public ValueTask<SupportState> RunAsync(SupportState state, AgentContext context)
    {
        log.Ran(context);
        return ValueTask.FromResult(state.With("draft"));
    }
}

public sealed class FinalizeNode(NodeLog log) : IAgentStep<SupportState>
{
    public ValueTask<SupportState> RunAsync(SupportState state, AgentContext context)
    {
        log.Ran(context);
        return ValueTask.FromResult(state.With("finalize"));
    }
}

/// <summary>Throws on the first attempt of each execution, then works.</summary>
public sealed class FlakyNode(NodeLog log) : IAgentStep<SupportState>
{
    public ValueTask<SupportState> RunAsync(SupportState state, AgentContext context)
    {
        log.Ran(context);
        return context.Attempt == 1
            ? throw new InvalidOperationException("the worker lost its connection")
            : ValueTask.FromResult(state.With("flaky"));
    }
}

public sealed class FlagNode(NodeLog log) : IAgentStep<SupportState>
{
    public ValueTask<SupportState> RunAsync(SupportState state, AgentContext context)
    {
        log.Ran(context);
        return ValueTask.FromResult(state.With("flag") with { Flagged = true });
    }
}

public sealed class NullNode(NodeLog log) : IAgentStep<SupportState>
{
    public ValueTask<SupportState> RunAsync(SupportState state, AgentContext context)
    {
        log.Ran(context);
        return ValueTask.FromResult<SupportState>(null!);
    }
}

/// <summary>Analyzes a ticket, pages on an outage, fails on spam, drafts a response otherwise, and finalizes.</summary>
public sealed class SupportIntakeGraph : IAgent<SupportState>
{
    public static AgentDefinition Definition { get; } = AgentGraph<SupportState>
        .Create("support-intake")
        .Version(3)
        .Requires("tickets.update", "customers.read")
        .Then<AnalyzeTicketNode>()
        .Branch(branch => branch
            .When(s => s.Severity == Severity.Outage)
                .Then<PageOnCallNode>()
            .When(s => s.Severity == Severity.Spam)
                .Fail(s => $"ticket '{s.Ticket}' is spam")
            .Otherwise()
                .Then<DraftResponseNode>())
        .Then<FinalizeNode>()
        .Build();
}

/// <summary>The same agent as <see cref="SupportIntakeGraph"/>, written as an agent class.</summary>
[Agent("support-intake-class", Version = 3, Requires = ["tickets.update", "customers.read"])]
public sealed partial class SupportIntakeClass(NodeLog log)
{
    [AgentNode(Start = true)]
    public async Task<NodeResult<SupportState>> Analyze(SupportState state, AgentContext context)
    {
        var analyzed = await new AnalyzeTicketNode(log).RunAsync(state, context);
        return analyzed.Severity switch
        {
            Severity.Outage => Next.Page(analyzed),
            Severity.Spam => Fail($"ticket '{analyzed.Ticket}' is spam"),
            _ => Next.Draft(analyzed),
        };
    }

    [AgentNode]
    public async Task<NodeResult<SupportState>> Page(SupportState state, AgentContext context)
        => Next.Finalize(await new PageOnCallNode(log).RunAsync(state, context));

    [AgentNode]
    public async Task<NodeResult<SupportState>> Draft(SupportState state, AgentContext context)
        => Next.Finalize(await new DraftResponseNode(log).RunAsync(state, context));

    [AgentNode]
    public async Task<NodeResult<SupportState>> Finalize(SupportState state, AgentContext context)
        => Complete(await new FinalizeNode(log).RunAsync(state, context));
}

/// <summary>Decides before any step: spam completes at once, anything else is analyzed and finalized.</summary>
public sealed class TriageFirstGraph : IAgent<SupportState>
{
    public static AgentDefinition Definition { get; } = AgentGraph<SupportState>
        .Create("triage-first")
        .Branch(branch => branch
            .When(s => s.Severity == Severity.Spam)
                .Complete())
        .Then<AnalyzeTicketNode>()
        .Then<FinalizeNode>()
        .Build();
}

/// <summary>Drafts twice, the second time under its own name, then decides in a branch nested in an arm.</summary>
public sealed class DraftTwiceGraph : IAgent<SupportState>
{
    public static AgentDefinition Definition { get; } = AgentGraph<SupportState>
        .Create("draft-twice")
        .Then<AnalyzeTicketNode>()
        .Then<DraftResponseNode>()
        .Then<DraftResponseNode>(name: "draft-again")
        .Branch(branch => branch
            .When(s => s.Severity != Severity.Low)
                .Branch(inner => inner
                    .When(s => s.Severity == Severity.Outage)
                        .Then<PageOnCallNode>()
                        .Complete())
                .Fail(_ => "only an outage is not low"))
        .Then<FinalizeNode>()
        .Build();
}

/// <summary>Its branch condition throws, so the run fails at the route after analyze-ticket.</summary>
public sealed class ThrowingRouteGraph : IAgent<SupportState>
{
    public static AgentDefinition Definition { get; } = AgentGraph<SupportState>
        .Create("throwing-route")
        .Then<AnalyzeTicketNode>()
        .Branch(branch => branch
            .When(s => s.Trail.Count > 0 ? throw new InvalidOperationException("the condition read a missing field") : false)
                .Then<PageOnCallNode>())
        .Then<FinalizeNode>()
        .Build();
}

/// <summary>Fails when its route sees the flag that only the step's returned object holds.</summary>
public sealed class IgnoredFlagGraph : IAgent<SupportState>
{
    public static AgentDefinition Definition { get; } = AgentGraph<SupportState>
        .Create("ignored-flag")
        .Then<FlagNode>()
        .Branch(branch => branch
            .When(s => s.Flagged)
                .Fail(_ => "the route read the step's returned object, not the committed state"))
        .Then<FinalizeNode>()
        .Build();
}

public sealed class NullStepGraph : IAgent<SupportState>
{
    public static AgentDefinition Definition { get; } = AgentGraph<SupportState>
        .Create("null-step")
        .Then<NullNode>()
        .Then<FinalizeNode>()
        .Build();
}

public sealed class FlakyGraph : IAgent<SupportState>
{
    public static AgentDefinition Definition { get; } = AgentGraph<SupportState>
        .Create("flaky")
        .Then<FlakyNode>()
        .Then<FinalizeNode>()
        .Build();
}

public sealed class FlakyLastGraph : IAgent<SupportState>
{
    public static AgentDefinition Definition { get; } = AgentGraph<SupportState>
        .Create("flaky-last")
        .Then<FinalizeNode>()
        .Then<FlakyNode>()
        .Build();
}

/// <summary>Two positions share the id <c>finalize</c>, so its static initializer throws.</summary>
public sealed class BrokenGraph : IAgent<SupportState>
{
    public static AgentDefinition Definition { get; } = AgentGraph<SupportState>
        .Create("broken")
        .Then<FinalizeNode>()
        .Then<FinalizeNode>()
        .Build();
}
