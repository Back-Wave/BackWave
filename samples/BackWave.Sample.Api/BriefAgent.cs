using BackWave.Pro.Agents;

namespace BackWave.Sample.Api;

public sealed record BriefState(string Subject, int Round, string? Source, IReadOnlyList<string> Findings, string? Brief);

[Agent("brief")]
public sealed partial class BriefAgent
{
    public static readonly string[] Sources = ["eu-oj", "news", "arxiv"];
    public const int EnoughFindings = 6;
    public const int MaxRounds = 3;

    [AgentNode(Start = true)]
    public NodeResult<BriefState> Plan(BriefState state) => SearchEverySource(state with { Round = 1 });

    [AgentNode]
    public NodeResult<BriefState> Search(BriefState state, AgentContext context)
    {
        if (state is { Source: "arxiv", Round: 1 } && context.Attempt == 1)
        {
            throw new TimeoutException("arxiv did not answer in time");
        }
        return Complete(state with { Findings = [$"{state.Source}: {state.Subject}, round {state.Round}"] });
    }

    [AgentNode]
    public NodeResult<BriefState> Evaluate(BriefState state, AgentContext context)
    {
        var found = context.Branches<BriefState>()!.Values
            .OfType<BranchOutcome<BriefState>.Completed>()
            .SelectMany(branch => branch.State.Findings);
        state = state with { Findings = [.. state.Findings, .. found] };
        return state.Findings.Count >= EnoughFindings || state.Round >= MaxRounds
            ? Next.Publish(state)
            : SearchEverySource(state with { Round = state.Round + 1 });
    }

    [AgentNode]
    public NodeResult<BriefState> Publish(BriefState state)
        => Complete(state with { Brief = $"{state.Subject}: {state.Findings.Count} findings from {state.Round} rounds" });

    private static NodeResult<BriefState> SearchEverySource(BriefState state)
        => FanOut(Next.Evaluate(state), [.. Sources.Select(source => (source, Next.Search(state with { Source = source, Findings = [] })))]);
}
