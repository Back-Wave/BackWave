using BackWave.Pro.Agents;

namespace BackWave.Tests.Agents.UseAndInclude;

public sealed class PlanNode(NodeLog log) : IAgentStep<ResearchState>
{
    public ValueTask<ResearchState> RunAsync(ResearchState state, AgentContext context)
    {
        log.Ran(context);
        return ValueTask.FromResult(state with { Notes = [.. state.Notes, "plan"] });
    }
}

public sealed class SearchNode(NodeLog log) : IAgentStep<ResearchState>
{
    public ValueTask<ResearchState> RunAsync(ResearchState state, AgentContext context)
    {
        log.Ran(context);
        return ValueTask.FromResult(state with { Round = state.Round + 1, Notes = [.. state.Notes, $"search {state.Round + 1}"] });
    }
}

public sealed class EvaluateNode(NodeLog log) : IAgentStep<ResearchState>
{
    public ValueTask<ResearchState> RunAsync(ResearchState state, AgentContext context)
    {
        log.Ran(context);
        return ValueTask.FromResult(state with { Notes = [.. state.Notes, "evaluate"] });
    }
}

public sealed class CritiqueNode(NodeLog log) : IAgentStep<ResearchState>
{
    public ValueTask<ResearchState> RunAsync(ResearchState state, AgentContext context)
    {
        log.Ran(context);
        return ValueTask.FromResult(state with { Notes = [.. state.Notes, "critique"] });
    }
}

public sealed class GenerateReportNode(NodeLog log) : IAgentStep<ResearchState>
{
    public ValueTask<ResearchState> RunAsync(ResearchState state, AgentContext context)
    {
        log.Ran(context);
        return ValueTask.FromResult(state with { Notes = [.. state.Notes, "report"] });
    }
}

/// <summary>Runs after an include, and changes nothing, so a run shows that the include's Complete reached it.</summary>
public sealed class WrapUpStep<TState>(NodeLog log) : IAgentStep<TState>
{
    public ValueTask<TState> RunAsync(TState state, AgentContext context)
    {
        log.Ran(context);
        return ValueTask.FromResult(state);
    }
}

public static class ResearchFragments
{
    /// <summary>Searches, searches again while fewer than two rounds ran, and evaluates.</summary>
    public static readonly AgentFragment<ResearchState> DeepSearch = AgentFragment<ResearchState>.Create("deep-search", f => f
        .Then<SearchNode>()
        .Branch(branch => branch
            .When(s => s.Round < 2)
                .Then<SearchNode>(name: "search-again"))
        .Then<EvaluateNode>());

    /// <summary>Plans, then uses <see cref="DeepSearch"/>.</summary>
    public static readonly AgentFragment<ResearchState> Outer = AgentFragment<ResearchState>.Create("outer", f => f
        .Then<PlanNode>()
        .Use(DeepSearch));
}

/// <summary>Runs <see cref="ResearchFragments.DeepSearch"/> twice, the second time under its own name.</summary>
public sealed class DeepResearchGraph : IAgent<ResearchState>
{
    public static AgentDefinition Definition { get; } = AgentGraph<ResearchState>
        .Create("deep-research")
        .Then<PlanNode>()
        .Use(ResearchFragments.DeepSearch)
        .Then<CritiqueNode>()
        .Use(ResearchFragments.DeepSearch, name: "second-pass")
        .Then<GenerateReportNode>()
        .Build();
}

/// <summary>Routes a ticket by its own code: pages on an outage, fails spam, and completes anything else.</summary>
[Agent("triage-router")]
public sealed partial class TriageRouter(NodeLog log)
{
    [AgentNode(Start = true)]
    public NodeResult<SupportState> Classify(SupportState state, AgentContext context)
    {
        log.Ran(context);
        return state.Severity switch
        {
            Severity.Outage => Next.PageOnCall(state.With("classify")),
            Severity.Spam => Fail($"ticket '{state.Ticket}' is spam"),
            _ => Complete(state.With("classify")),
        };
    }

    [AgentNode(MovedFrom = ["Page"])]
    public NodeResult<SupportState> PageOnCall(SupportState state, AgentContext context)
    {
        log.Ran(context);
        return Complete(state.With("page"));
    }
}

public sealed class TriagedIntakeGraph : IAgent<SupportState>
{
    public static AgentDefinition Definition { get; } = AgentGraph<SupportState>
        .Create("triaged-intake")
        .Then<AnalyzeTicketNode>()
        .Include<TriageRouter>("triage")
        .Then<FinalizeNode>()
        .Build();
}

/// <summary>Includes <see cref="TriageRouter"/> twice, under two prefixes, and starts at the first.</summary>
public sealed class TwiceTriagedGraph : IAgent<SupportState>
{
    public static AgentDefinition Definition { get; } = AgentGraph<SupportState>
        .Create("twice-triaged")
        .Include<TriageRouter>("first")
        .Then<DraftResponseNode>()
        .Include<TriageRouter>("second")
        .Then<FinalizeNode>()
        .Build();
}

/// <summary>Includes the refund agent, whose capability the graph does not declare itself.</summary>
public sealed class RefundDeskGraph : IAgent<RefundState>
{
    public static AgentDefinition Definition { get; } = AgentGraph<RefundState>
        .Create("refund-desk-graph")
        .Include<RefundAgent>("refund")
        .Then<WrapUpStep<RefundState>>()
        .Build();
}

/// <summary>Includes the guardian agent, which starts a ward as a child run.</summary>
public sealed class GuardianDeskGraph : IAgent<GuardianState>
{
    public static AgentDefinition Definition { get; } = AgentGraph<GuardianState>
        .Create("guardian-desk")
        .Include<GuardianAgent>("guard")
        .Then<WrapUpStep<GuardianState>>()
        .Build();
}

/// <summary>Includes the survey agent, which fans out to three branches and joins them.</summary>
public sealed class SurveyDeskGraph : IAgent<SurveyState>
{
    public static AgentDefinition Definition { get; } = AgentGraph<SurveyState>
        .Create("survey-desk")
        .Include<SurveyAgent>("survey")
        .Then<WrapUpStep<SurveyState>>()
        .Build();
}

/// <summary>Includes the sleeper agent, which waits thirty days before it wakes.</summary>
public sealed class SleeperDeskGraph : IAgent<RouteState>
{
    public static AgentDefinition Definition { get; } = AgentGraph<RouteState>
        .Create("sleeper-desk")
        .Include<SleeperAgent>("nap")
        .Then<WrapUpStep<RouteState>>()
        .Build();
}

/// <summary>Returns the result its ticket names, so a test can read how an include re-targets each kind.</summary>
[Agent("shapes")]
public sealed partial class ShapesAgent
{
    public static readonly DateTimeOffset Noon = new(2027, 1, 1, 12, 0, 0, TimeSpan.Zero);

    [AgentNode(Start = true)]
    public NodeResult<SupportState> Pick(SupportState state) => state.Ticket switch
    {
        "continue" => Next.Done(state),
        "delay" => Delay(TimeSpan.FromHours(1), Next.Done(state)),
        "delay-until" => Delay(Noon, Next.Done(state)),
        "effect" => Effect(state, new IssueRefund("order-1", 10m), then: Next.Done),
        "child" => StartChild<WardAgent, WardState>(state, new WardState("complete"), then: Next.Done),
        "fan-out" => FanOut(Next.Done(state), ("one", Next.Done(state)), ("two", Next.Done(state))),
        "suspend" => Suspend.For<Approve>(state, TimeSpan.FromHours(2)),
        "fail" => Fail("the ticket is unreadable"),
        "nowhere" => new NodeResult<SupportState>.Continue("finalize", state),
        _ => Complete(state),
    };

    [AgentNode]
    public NodeResult<SupportState> Done(SupportState state) => Complete(state);
}

public sealed class ShapesGraph : IAgent<SupportState>
{
    public static AgentDefinition Definition { get; } = AgentGraph<SupportState>
        .Create("shapes-graph")
        .Include<ShapesAgent>("shapes")
        .Then<FinalizeNode>()
        .Build();
}

/// <summary>A graph that includes itself, so its Definition is not built when the include reads it.</summary>
public sealed class SelfIncludingGraph : IAgent<SupportState>
{
    public static AgentDefinition Definition { get; } = AgentGraph<SupportState>
        .Create("self-including")
        .Then<AnalyzeTicketNode>()
        .Include<SelfIncludingGraph>("again")
        .Build();
}

/// <summary>An agent written by hand, whose start node's name breaks the position id rule.</summary>
public sealed class OddNamesAgent : IAgent<SupportState>
{
    public static AgentDefinition Definition { get; } = new AgentDefinition<SupportState>(
        "odd-names", 1, "_start", new Dictionary<string, AgentNode<SupportState>>
        {
            ["_start"] = (_, state, _) => ValueTask.FromResult<NodeResult<SupportState>>(new NodeResult<SupportState>.Complete(state)),
        });
}

/// <summary>An agent written by hand that says its nodes take <see cref="SupportState"/>, but keeps <see cref="RouteState"/>.</summary>
public sealed class MismatchedAgent : IAgent<SupportState>
{
    public static AgentDefinition Definition { get; } = new AgentDefinition<RouteState>(
        "mismatched", 1, "Go", new Dictionary<string, AgentNode<RouteState>>
        {
            ["Go"] = (_, state, _) => ValueTask.FromResult<NodeResult<RouteState>>(new NodeResult<RouteState>.Complete(state)),
        });
}

/// <summary>Ends a loop right after an include, with an Until that throws, so a test reads the failure's subject.</summary>
public sealed class IncludedLoopEndGraph : IAgent<SupportState>
{
    public static AgentDefinition Definition { get; } = AgentGraph<SupportState>
        .Create("included-loop-end")
        .Repeat(loop => loop
            .Include<TriageRouter>("triage")
            .Until(s => s.Trail.Count > 0 ? throw new InvalidOperationException($"ticket '{s.Ticket}' has no order") : true)
            .MaxIterations(3), name: "triage-loop")
        .Build();
}
