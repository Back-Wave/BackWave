using System.Text.Json.Serialization;
using BackWave.Pro.Agents;

namespace BackWave.Tests.Agents;

public sealed record FindingsState(string Objective, string? Down, List<string> Findings, List<string> Trail)
{
    public FindingsState With(string mark) => this with { Trail = [.. Trail, mark] };

    public FindingsState Found(string source) => this with { Findings = [.. Findings, $"{source} on {Objective}"] };
}

[JsonSerializable(typeof(FindingsState))]
public partial class ParallelTestJson : JsonSerializerContext;

public sealed class PlanNode(NodeLog log) : IAgentStep<FindingsState>
{
    public ValueTask<FindingsState> RunAsync(FindingsState state, AgentContext context)
    {
        log.Ran(context);
        return ValueTask.FromResult(state.With("plan"));
    }
}

public sealed class SearchWebNode(NodeLog log) : IAgentStep<FindingsState>
{
    public ValueTask<FindingsState> RunAsync(FindingsState state, AgentContext context)
    {
        log.Ran(context);
        return ValueTask.FromResult(state.Found("web"));
    }
}

public sealed class SearchDocumentsNode(NodeLog log) : IAgentStep<FindingsState>
{
    public ValueTask<FindingsState> RunAsync(FindingsState state, AgentContext context)
    {
        log.Ran(context);
        return ValueTask.FromResult(state.Found("documents"));
    }
}

public sealed class SearchDatabaseNode(NodeLog log) : IAgentStep<FindingsState>
{
    public ValueTask<FindingsState> RunAsync(FindingsState state, AgentContext context)
    {
        log.Ran(context);
        return state.Down == "database"
            ? throw new InvalidOperationException("the database is down")
            : ValueTask.FromResult(state.Found("database"));
    }
}

public sealed class MergeFindingsNode(NodeLog log) : IAgentJoin<FindingsState>
{
    public ValueTask<FindingsState> JoinAsync(FindingsState state, IReadOnlyDictionary<string, BranchOutcome<FindingsState>> branches, AgentContext context)
    {
        log.Ran(context);
        var outcomes = branches.OrderBy(b => b.Key, StringComparer.Ordinal).Select(b => b.Value switch
        {
            BranchOutcome<FindingsState>.Completed c => $"{b.Key}: completed with {string.Join(", ", c.State.Findings)}",
            BranchOutcome<FindingsState>.Failed f => $"{b.Key}: failed ({f.Reason})",
            BranchOutcome<FindingsState>.Skipped => $"{b.Key}: skipped",
            _ => throw new InvalidOperationException(),
        });
        return ValueTask.FromResult(state.With("merge") with { Findings = [.. outcomes] });
    }
}

public sealed class NullSearchNode(NodeLog log) : IAgentStep<FindingsState>
{
    public ValueTask<FindingsState> RunAsync(FindingsState state, AgentContext context)
    {
        log.Ran(context);
        return ValueTask.FromResult<FindingsState>(null!);
    }
}

public sealed class NullJoinNode(NodeLog log) : IAgentJoin<FindingsState>
{
    public ValueTask<FindingsState> JoinAsync(FindingsState state, IReadOnlyDictionary<string, BranchOutcome<FindingsState>> branches, AgentContext context)
    {
        log.Ran(context);
        return ValueTask.FromResult<FindingsState>(null!);
    }
}

public sealed class EvaluateNode(NodeLog log) : IAgentStep<FindingsState>
{
    public ValueTask<FindingsState> RunAsync(FindingsState state, AgentContext context)
    {
        log.Ran(context);
        return ValueTask.FromResult(state.With("evaluate"));
    }
}

public sealed class GenerateReportNode(NodeLog log) : IAgentStep<FindingsState>
{
    public ValueTask<FindingsState> RunAsync(FindingsState state, AgentContext context)
    {
        log.Ran(context);
        return ValueTask.FromResult(state.With("report"));
    }
}

public sealed class ResearchParallelGraph : IAgent<FindingsState>
{
    public static AgentDefinition Definition { get; } = AgentGraph<FindingsState>
        .Create("research-parallel")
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

/// <summary>The parallel block of <see cref="ResearchParallelGraph"/> in a fragment, used under a name.</summary>
public sealed class FragmentParallelGraph : IAgent<FindingsState>
{
    public static readonly AgentFragment<FindingsState> Search = AgentFragment<FindingsState>.Create("search", f => f
        .Parallel(parallel => parallel
            .Branch<SearchWebNode>()
            .Branch<SearchDocumentsNode>()
            .Join<MergeFindingsNode>()));

    public static AgentDefinition Definition { get; } = AgentGraph<FindingsState>
        .Create("fragment-parallel")
        .Then<PlanNode>()
        .Use(Search, name: "first")
        .Then<EvaluateNode>()
        .Build();
}

[Agent("research-parallel-class")]
public sealed partial class ResearchParallelClass(NodeLog log)
{
    [AgentNode(Start = true)]
    public async Task<NodeResult<FindingsState>> Plan(FindingsState state, AgentContext context)
    {
        var planned = await new PlanNode(log).RunAsync(state, context);
        return FanOut(
            Next.Merge(planned),
            ("search-web", Next.Web(planned)),
            ("search-documents", Next.Documents(planned)),
            ("search-database", Next.Database(planned)));
    }

    [AgentNode]
    public async Task<NodeResult<FindingsState>> Web(FindingsState state, AgentContext context) => Complete(await new SearchWebNode(log).RunAsync(state, context));

    [AgentNode]
    public async Task<NodeResult<FindingsState>> Documents(FindingsState state, AgentContext context)
        => Complete(await new SearchDocumentsNode(log).RunAsync(state, context));

    [AgentNode]
    public async Task<NodeResult<FindingsState>> Database(FindingsState state, AgentContext context)
        => Complete(await new SearchDatabaseNode(log).RunAsync(state, context));

    [AgentNode]
    public async Task<NodeResult<FindingsState>> Merge(FindingsState state, AgentContext context)
        => Next.Evaluate(await new MergeFindingsNode(log).JoinAsync(state, context.Branches<FindingsState>()!, context));

    [AgentNode]
    public async Task<NodeResult<FindingsState>> Evaluate(FindingsState state, AgentContext context)
        => Next.Report(await new EvaluateNode(log).RunAsync(state, context));

    [AgentNode]
    public async Task<NodeResult<FindingsState>> Report(FindingsState state, AgentContext context)
        => Complete(await new GenerateReportNode(log).RunAsync(state, context));
}

public sealed class ParallelFirstGraph : IAgent<FindingsState>
{
    public static AgentDefinition Definition { get; } = AgentGraph<FindingsState>
        .Create("parallel-first")
        .Parallel(parallel => parallel
            .Branch<SearchWebNode>()
            .Branch<SearchDocumentsNode>()
            .Join<MergeFindingsNode>())
        .Then<GenerateReportNode>()
        .Build();
}

public sealed class OneBranchGraph : IAgent<FindingsState>
{
    public static AgentDefinition Definition { get; } = AgentGraph<FindingsState>
        .Create("one-branch")
        .Then<PlanNode>()
        .Parallel(parallel => parallel
            .Branch<SearchWebNode>()
            .Join<MergeFindingsNode>())
        .Build();
}

public sealed class WidestParallelGraph : IAgent<FindingsState>
{
    public static AgentDefinition Definition { get; } = AgentGraph<FindingsState>
        .Create("widest-parallel")
        .Then<PlanNode>()
        .Parallel(parallel =>
        {
            for (var i = 1; i <= NodeResult<FindingsState>.FanOut.MaxBranches; i++)
            {
                parallel.Branch<SearchWebNode>(name: $"web-{i:D2}");
            }
            parallel.Join<MergeFindingsNode>();
        })
        .Build();
}

public sealed class NullJoinGraph : IAgent<FindingsState>
{
    public static AgentDefinition Definition { get; } = AgentGraph<FindingsState>
        .Create("null-join")
        .Parallel(parallel => parallel
            .Branch<SearchWebNode>()
            .Join<NullJoinNode>())
        .Then<GenerateReportNode>()
        .Build();
}

public sealed class NullBranchGraph : IAgent<FindingsState>
{
    public static AgentDefinition Definition { get; } = AgentGraph<FindingsState>
        .Create("null-branch")
        .Parallel(parallel => parallel
            .Branch<SearchWebNode>()
            .Branch<NullSearchNode>()
            .Join<MergeFindingsNode>())
        .Build();
}
