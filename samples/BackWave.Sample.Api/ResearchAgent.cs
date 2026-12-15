using BackWave.Pro.Agents;

namespace BackWave.Sample.Api;

/// <summary>What one search round found, and whether the next sources lie outside the agreed scope.</summary>
public sealed record SearchResult(IReadOnlyList<string> Items, bool NeedsWiderScope);

/// <summary>
/// The search the research agent calls. A real app puts a search API or a model behind it. It must only read:
/// a call made straight from a node passes no policy, spends no budget, and no revoke stops it. Anything that
/// spends money or writes goes through an <c>[Effect]</c> with a <c>Spend</c> budget, as <see cref="IssueRefund"/> does.
/// </summary>
public interface IResearcher
{
    ValueTask<SearchResult> SearchAsync(string objective, int round, bool wideScope, CancellationToken cancellationToken);
}

/// <summary>
/// A scripted researcher with no network: round 1 reads the internal wiki, round 2 needs the partner journals,
/// which are outside the agreed scope until someone widens it, and every later round reads the public web.
/// </summary>
public sealed class ScriptedResearcher : IResearcher
{
    public ValueTask<SearchResult> SearchAsync(string objective, int round, bool wideScope, CancellationToken cancellationToken)
        => ValueTask.FromResult(Script(objective, round, wideScope));

    public static SearchResult Script(string objective, int round, bool wideScope) => round switch
    {
        1 => new([$"wiki: {objective} overview", $"wiki: {objective} past incidents"], NeedsWiderScope: false),
        2 when !wideScope => new([], NeedsWiderScope: true),
        2 => new([$"journal: {objective} benchmark study", $"journal: {objective} field survey", $"journal: {objective} cost model"], NeedsWiderScope: false),
        _ => new([$"web: {objective} round {round} article"], NeedsWiderScope: false),
    };
}

public sealed record ResearchState(string Objective, int Round, IReadOnlyList<string> Findings, bool WideScope, string? Note);

/// <summary>A person's answer to widening the research scope.</summary>
[AgentSignal("approve-scope")]
public sealed partial record ApproveScope(bool Approved, string By);

/// <summary>
/// Plans, then searches and evaluates until it has enough findings or runs out of rounds. When a round needs
/// sources outside the agreed scope, it suspends until a person approves or declines the wider scope. Its search
/// is a read with no side effects, so it calls <see cref="IResearcher"/> directly and needs no governance.
/// </summary>
[Agent("research")]
public sealed partial class ResearchAgent(IResearcher researcher)
{
    public const int EnoughFindings = 6;
    public const int MaxRounds = 5;
    public static readonly TimeSpan ScopeApprovalTimeout = TimeSpan.FromDays(2);

    [AgentNode(Start = true)]
    public NodeResult<ResearchState> Plan(ResearchState state) => Next.Search(state with { Round = 1 });

    [AgentNode]
    public async Task<NodeResult<ResearchState>> Search(ResearchState state, AgentContext context)
    {
        if (context.TimedOut)
        {
            return Complete(state with { Note = "no one answered the scope request in time" });
        }
        if (context.Signal<ApproveScope>() is { } answer)
        {
            if (!answer.Approved)
            {
                return Complete(state with { Note = $"{answer.By} declined the wider scope" });
            }
            state = state with { WideScope = true, Note = $"{answer.By} approved the wider scope" };
        }

        var found = await researcher.SearchAsync(state.Objective, state.Round, state.WideScope, context.CancellationToken);
        return found.NeedsWiderScope
            ? Suspend.For<ApproveScope>(state, ScopeApprovalTimeout)
            : Next.Evaluate(state with { Findings = [.. state.Findings, .. found.Items] });
    }

    [AgentNode]
    public NodeResult<ResearchState> Evaluate(ResearchState state)
        => state.Findings.Count >= EnoughFindings || state.Round >= MaxRounds
            ? Complete(state)
            : Next.Search(state with { Round = state.Round + 1 });
}
