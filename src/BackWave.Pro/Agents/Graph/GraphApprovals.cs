namespace BackWave.Pro.Agents;

/// <summary>
/// The <see cref="AgentGraph{TState}.RequireApproval{TEffect}"/> calls of a graph, which <see cref="AgentGraph{TState}.Build"/>
/// checks and turns into policies that <c>Add&lt;TAgent&gt;</c> scopes to the graph's agent.
/// </summary>
internal sealed class GraphApprovals
{
    private readonly List<Approval> _approvals = [];

    public void Add<TEffect>(Func<TEffect, bool> predicate, string reason)
        where TEffect : class, IEffectContract
        => _approvals.Add(new Approval(
            TEffect.EffectName, typeof(TEffect).Name, reason,
            name => EffectPolicy.Of<TEffect>(name, request => predicate(request.Effect) ? PolicyDecision.RequireApproval(reason) : PolicyDecision.Allow)));

    private static string PolicyName(string graph, int version, string effectType) => $"RequireApproval<{effectType}> of graph {graph} version {version}";

    public IEnumerable<string> Problems(string graph, int version)
    {
        foreach (var repeated in _approvals.GroupBy(a => a.Effect, StringComparer.Ordinal).Where(g => g.Count() > 1))
        {
            var type = repeated.First().EffectType;
            yield return $"RequireApproval<{type}> is called {repeated.Count()} times. A graph asks once per effect, because the decision trace " +
                $"names its policy '{PolicyName(graph, version, type)}'. Join the predicates into one call with ||.";
        }
        foreach (var unexplained in _approvals.Where(a => string.IsNullOrWhiteSpace(a.Reason)))
        {
            yield return $"RequireApproval<{unexplained.EffectType}> has no reason. " +
                "Pass the reason the decision record shows, such as reason: \"a refund over 50.00 needs a person\".";
        }
    }

    public IReadOnlyList<EffectPolicy> Policies(string graph, int version)
        => [.. _approvals.Select(a => a.Policy(PolicyName(graph, version, a.EffectType)))];

    private sealed record Approval(string Effect, string EffectType, string Reason, Func<string, EffectPolicy> Policy);
}
