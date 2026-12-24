using BackWave.Pro.Agents;

namespace BackWave.Pro.Dashboard;

internal abstract record GraphKey
{
    private const string NodePrefix = "node:";
    private const string GatePrefix = "gate:";

    private GraphKey()
    {
    }

    public abstract string Id { get; }

    public abstract string Label { get; }

    public sealed record Start : GraphKey
    {
        public override string Id => "start";

        public override string Label => "start";
    }

    public sealed record End : GraphKey
    {
        public override string Id => "end";

        public override string Label => "end";
    }

    public sealed record Node(string Name) : GraphKey
    {
        public override string Id => NodePrefix + Name;

        public override string Label => Name;
    }

    public sealed record Gate(string Effect) : GraphKey
    {
        public override string Id => GatePrefix + Effect;

        public override string Label => Effect;
    }

    public static GraphKey? Parse(string? id) => id switch
    {
        null => null,
        "start" => new Start(),
        "end" => new End(),
        _ when id.StartsWith(NodePrefix, StringComparison.Ordinal) && id.Length > NodePrefix.Length => new Node(id[NodePrefix.Length..]),
        _ when id.StartsWith(GatePrefix, StringComparison.Ordinal) && id.Length > GatePrefix.Length => new Gate(id[GatePrefix.Length..]),
        _ => null,
    };

    public static GraphKey? Of(AgentSlotView slot) => slot switch
    {
        { Kind: AgentSlotKind.Node, Node: { } node } => new Node(node),
        { Kind: AgentSlotKind.Governed, Effect: { } effect } => new Gate(effect),
        _ => null,
    };
}

internal enum GraphNodeState
{
    Unvisited,

    Succeeded,

    Failed,

    Running,

    Waiting,

    Held,

    Cancelled,
}

internal enum HoldBadge
{
    Quarantined,

    Paused,
}

internal enum GraphEdgeKind
{
    Start,

    Next,

    Delay,

    Signal,

    FanOut,

    Join,

    Effect,

    Pending,

    Child,

    End,
}

internal sealed record GraphNode(GraphKey Key, GraphNodeState State, int Visits, int Failures, bool Current, HoldBadge? Hold, string? Caption);

internal sealed record GraphEdge(GraphKey From, GraphKey To, GraphEdgeKind Kind, int Count, int? FanOut, string Label);

internal sealed record AgentGraphModel(
    IReadOnlyList<GraphNode> Nodes, IReadOnlyList<GraphEdge> Edges, IReadOnlyList<string> NotVisited, GraphKey? Current, bool HistoryPurged);

internal static partial class AgentGraph
{
    public static AgentGraphModel Observe(string startNode, IReadOnlyList<string> definedNodes, IReadOnlyList<AgentSlotView> slots, AgentRun run)
    {
        var graph = new Observed();
        var start = new GraphKey.Start();
        graph.Mention(start);
        graph.Add(start, new GraphKey.Node(startNode), GraphEdgeKind.Start);

        var joinOf = new Dictionary<string, string>(StringComparer.Ordinal);
        var lastChildStart = run.Wait?.ChildRunId is null ? -1 : LastIndex(slots, s => s.Decision is AgentSlotDecision.StartChild);
        for (var i = 0; i < slots.Count; i++)
        {
            var slot = slots[i];
            if (ForkOf(slot.Decision) is { } fork)
            {
                foreach (var route in fork.Branches)
                {
                    joinOf[route.Name] = fork.Join;
                }
            }
            var key = GraphKey.Of(slot);
            if (key is null)
            {
                continue;
            }
            if (slot.IsVisit())
            {
                graph.Visit(key, slot);
            }
            if (slot.PassesThrough())
            {
                continue;
            }
            if (slot.Branch is { } branch)
            {
                if (EndsBranch(slot) && joinOf.TryGetValue(branch, out var joinNode))
                {
                    graph.Add(key, new GraphKey.Node(joinNode), GraphEdgeKind.Join);
                }
                continue;
            }
            switch (slot.Decision)
            {
                case AgentSlotDecision.Continue c:
                    graph.Add(key, new GraphKey.Node(c.Next), GraphEdgeKind.Next);
                    break;
                case AgentSlotDecision.Delay d:
                    graph.Add(key, new GraphKey.Node(d.Next), GraphEdgeKind.Delay);
                    break;
                case AgentSlotDecision.Suspend:
                    graph.Add(key, key, GraphEdgeKind.Signal);
                    break;
                case AgentSlotDecision.FanOut f:
                    foreach (var group in f.Branches.GroupBy(b => b.Node, StringComparer.Ordinal))
                    {
                        graph.Add(key, new GraphKey.Node(group.Key), GraphEdgeKind.FanOut, fanOut: group.Count());
                    }
                    break;
                case AgentSlotDecision.Propose p:
                    graph.Add(key, new GraphKey.Gate(p.Effect), GraphEdgeKind.Effect);
                    break;
                case AgentSlotDecision.StartChild s:
                    graph.Add(key, new GraphKey.Node(s.Next), GraphEdgeKind.Child, child: s.Agent, live: i == lastChildStart);
                    break;
                case AgentSlotDecision.Govern g:
                    graph.Add(key, new GraphKey.Node(g.Next), GraphEdgeKind.Next);
                    break;
                case AgentSlotDecision.Complete or AgentSlotDecision.Fail or AgentSlotDecision.Refuse:
                    graph.Add(key, new GraphKey.End(), GraphEdgeKind.End);
                    break;
            }
        }
        if (run.Wait?.Approval is { } approval
            && slots.FirstOrDefault(s => s.ExecutionId == approval.ActionId)?.Decision is AgentSlotDecision.Propose proposed)
        {
            graph.Add(new GraphKey.Gate(approval.Effect), new GraphKey.Node(proposed.Next), GraphEdgeKind.Pending);
        }

        var current = AgentSteps.CurrentSlot(run, slots) is { } at ? GraphKey.Of(at) : null;
        var nodes = graph.Keys
            .Where(k => k is not GraphKey.End)
            .Concat(graph.Keys.Where(k => k is GraphKey.End))
            .Select(k => NodeOf(k, graph.VisitsOf(k), slots, run, k == current))
            .ToList();
        var placed = nodes.Select(n => n.Key).ToHashSet();
        var notVisited = definedNodes.Where(n => !placed.Contains(new GraphKey.Node(n))).ToList();
        var purged = run.Segments.Count > 0 && run.Segments[0] != run.RunId;
        return new AgentGraphModel(nodes, graph.Edges(), notVisited, current, purged);
    }

    private static (IReadOnlyList<AgentBranchRoute> Branches, string Join)? ForkOf(AgentSlotDecision? decision) => decision switch
    {
        AgentSlotDecision.FanOut f => (f.Branches, f.Join),
        AgentSlotDecision.Fork f => (f.Branches, f.Join),
        _ => null,
    };

    private static bool EndsBranch(AgentSlotView slot) => slot.Decision is AgentSlotDecision.Complete or AgentSlotDecision.Fail or AgentSlotDecision.Refuse
        || slot.Status is AgentSlotStatus.Failed or AgentSlotStatus.Cancelled;

    private static int LastIndex(IReadOnlyList<AgentSlotView> slots, Func<AgentSlotView, bool> match)
    {
        for (var i = slots.Count - 1; i >= 0; i--)
        {
            if (match(slots[i]))
            {
                return i;
            }
        }
        return -1;
    }

    private static GraphNode NodeOf(GraphKey key, IReadOnlyList<AgentSlotView> visits, IReadOnlyList<AgentSlotView> slots, AgentRun run, bool current)
    {
        if (key is GraphKey.Start or GraphKey.End)
        {
            return new GraphNode(key, GraphNodeState.Succeeded, 0, 0, false, null, null);
        }
        if (key is GraphKey.Gate { Effect: var effect } && visits.Count == 0
            && slots.LastOrDefault(s => s.Kind == AgentSlotKind.Governed && s.Effect == effect && s.Status == AgentSlotStatus.Cancelled) is { } cancelled)
        {
            visits = [cancelled];
        }
        var hold = current ? HoldOf(run.Wait) : null;
        var latest = LatestOf(key, slots);
        var failures = visits.Count(v => v.Status == AgentSlotStatus.Failed || v.Decision is AgentSlotDecision.Fail or AgentSlotDecision.Refuse)
            + (latest is not null && !visits.Contains(latest) && Ending(latest) == GraphNodeState.Failed ? 1 : 0);
        var caption = visits is [.., { Branch: null, Decision: AgentSlotDecision.Refuse }] ? "refused"
            : key is GraphKey.Gate ? GateCaption(visits, slots)
            : latest is { Decision: AgentSlotDecision.End end } && !visits.Contains(latest)
                ? EndedCaption(visits.Count, end.Status)
            : null;
        return new GraphNode(key, StateOf(visits, latest, run, current, hold), visits.Count, failures, current, hold, caption);
    }

    private static HoldBadge? HoldOf(AgentWait? wait) => wait?.Reason switch
    {
        AgentWaitReason.Quarantined => HoldBadge.Quarantined,
        AgentWaitReason.Paused => HoldBadge.Paused,
        _ => null,
    };

    private static GraphNodeState StateOf(IReadOnlyList<AgentSlotView> visits, AgentSlotView? latest, AgentRun run, bool current, HoldBadge? hold)
    {
        if (current)
        {
            return hold is not null ? GraphNodeState.Held : run.Status == AgentRunStatus.Waiting ? GraphNodeState.Waiting : GraphNodeState.Running;
        }
        if (visits.Count == 0)
        {
            return (latest is null ? null : Ending(latest)) ?? GraphNodeState.Unvisited;
        }
        var last = visits[^1];
        if (last.IsOpen())
        {
            return last.Status != AgentSlotStatus.Queued || run.Status == AgentRunStatus.Running ? GraphNodeState.Running : GraphNodeState.Waiting;
        }
        if (visits.Any(v => v.Status == AgentSlotStatus.Failed))
        {
            return GraphNodeState.Failed;
        }
        return Ending(latest ?? last) ?? ((latest ?? last) is { Branch: null, Decision: AgentSlotDecision.Fail or AgentSlotDecision.Refuse }
            ? GraphNodeState.Failed
            : GraphNodeState.Succeeded);
    }

    public static string Visits(int count) => $"{count} visit{(count == 1 ? "" : "s")}";

    public static string EndedCaption(int visits, AgentRunStatus ending)
        => visits == 0 ? $"{Word(ending)} before it ran" : $"{Visits(visits)}, then {Word(ending)}";

    private static string Word(AgentRunStatus status) => status.ToString().ToLowerInvariant();

    public static string NodeMeta(GraphNode node, bool historyPurged) => node.Caption ?? node switch
    {
        { State: GraphNodeState.Unvisited } => historyPurged ? "in purged segment" : "not visited",
        { Visits: 0, State: GraphNodeState.Cancelled } => EndedCaption(0, AgentRunStatus.Cancelled),
        { Visits: 0, State: GraphNodeState.Failed } => EndedCaption(0, AgentRunStatus.Failed),
        _ => Visits(node.Visits),
    };

    public static IReadOnlyList<string> CaptionLines(string caption)
    {
        if (caption.Length <= NodeCaptionChars || !caption.Contains(' '))
        {
            return [caption];
        }
        var cut = Enumerable.Range(0, caption.Length).Where(i => caption[i] == ' ').MinBy(i => Math.Max(i, caption.Length - i - 1));
        return [caption[..cut], caption[(cut + 1)..]];
    }

    public static AgentSlotView? LatestOf(GraphKey key, IReadOnlyList<AgentSlotView> slots)
        => slots.LastOrDefault(s => GraphKey.Of(s) == key
            && (!s.PassesThrough() || s.Decision is AgentSlotDecision.End)
            && s.Decision is not AgentSlotDecision.AwaitApproval);

    private static GraphNodeState? Ending(AgentSlotView slot) => slot switch
    {
        { Status: AgentSlotStatus.Failed } or { Decision: AgentSlotDecision.End { Status: AgentRunStatus.Failed } } => GraphNodeState.Failed,
        { Status: AgentSlotStatus.Cancelled } or { Decision: AgentSlotDecision.End } => GraphNodeState.Cancelled,
        _ => null,
    };

    private static string GateCaption(IReadOnlyList<AgentSlotView> visits, IReadOnlyList<AgentSlotView> slots)
    {
        if (visits.Count == 0)
        {
            return "not reached";
        }
        var last = visits[^1];
        var asked = false;
        string? waitsFor = null;
        for (var i = IndexOf(slots, last) - 1; i >= 0 && slots[i] is { Kind: AgentSlotKind.Governed } before && before.Effect == last.Effect; i--)
        {
            if (before.IsVisit())
            {
                break;
            }
            asked |= before.Decision is AgentSlotDecision.AwaitApproval;
            waitsFor ??= before.Decision switch
            {
                AgentSlotDecision.AwaitApproval => "needs approval",
                AgentSlotDecision.Hold { Reason: AgentWaitReason.BudgetExhausted } => "budget exhausted",
                AgentSlotDecision.Hold { Reason: AgentWaitReason.Paused } => "paused",
                AgentSlotDecision.Hold { Reason: AgentWaitReason.Quarantined } => "quarantined",
                _ => null,
            };
        }
        return last switch
        {
            { Decision: AgentSlotDecision.Govern { Outcome: AgentEffectOutcome.Succeeded } } => asked ? "approved" : "allowed",
            { Decision: AgentSlotDecision.Govern { Outcome: AgentEffectOutcome.Denied } } => "denied",
            { Decision: AgentSlotDecision.Govern } => "outcome unknown",
            { Status: AgentSlotStatus.Failed } => "failed",
            { Status: AgentSlotStatus.Cancelled } => "cancelled",
            { Status: AgentSlotStatus.Running or AgentSlotStatus.Retrying } => "deciding",
            _ => waitsFor ?? "deciding",
        };
    }

    private static int IndexOf(IReadOnlyList<AgentSlotView> slots, AgentSlotView slot)
    {
        for (var i = 0; i < slots.Count; i++)
        {
            if (slots[i].ExecutionId == slot.ExecutionId)
            {
                return i;
            }
        }
        return -1;
    }

    private sealed class Observed
    {
        private readonly List<GraphKey> _keys = [];
        private readonly Dictionary<GraphKey, List<AgentSlotView>> _visits = [];
        private readonly List<EdgeTally> _edges = [];
        private readonly Dictionary<(GraphKey From, GraphKey To, GraphEdgeKind Kind), EdgeTally> _edgeOf = [];

        public IReadOnlyList<GraphKey> Keys => _keys;

        public void Mention(GraphKey key)
        {
            if (_visits.TryAdd(key, []))
            {
                _keys.Add(key);
            }
        }

        public void Visit(GraphKey key, AgentSlotView slot)
        {
            Mention(key);
            _visits[key].Add(slot);
        }

        public IReadOnlyList<AgentSlotView> VisitsOf(GraphKey key) => _visits[key];

        public void Add(GraphKey from, GraphKey to, GraphEdgeKind kind, int? fanOut = null, string? child = null, bool live = false)
        {
            Mention(from);
            Mention(to);
            var key = (from, to, kind);
            if (!_edgeOf.TryGetValue(key, out var tally))
            {
                tally = new EdgeTally(from, to, kind);
                _edgeOf[key] = tally;
                _edges.Add(tally);
            }
            tally.Count++;
            if (fanOut is { } width)
            {
                tally.FanOut = Math.Max(tally.FanOut ?? 0, width);
            }
            tally.Child = child ?? tally.Child;
            tally.Live |= live;
        }

        public IReadOnlyList<GraphEdge> Edges() => [.. _edges.Select(t => new GraphEdge(t.From, t.To, t.Kind, t.Count, t.FanOut, LabelOf(t)))];

        private static string LabelOf(EdgeTally edge) => edge.Kind switch
        {
            GraphEdgeKind.FanOut => $"fan-out ×{edge.FanOut}{(edge.Count > 1 ? $" · {edge.Count}×" : "")}",
            GraphEdgeKind.Join => $"join · {edge.Count}",
            GraphEdgeKind.Signal => "suspend · signal",
            GraphEdgeKind.Delay => $"delay · {edge.Count}×",
            GraphEdgeKind.Child => $"child {edge.Child}{(edge.Live ? " · running" : "")}",
            GraphEdgeKind.Pending => "on approval",
            _ => edge.Count > 1 ? $"{edge.Count}×" : "",
        };

        private sealed class EdgeTally(GraphKey from, GraphKey to, GraphEdgeKind kind)
        {
            public GraphKey From { get; } = from;

            public GraphKey To { get; } = to;

            public GraphEdgeKind Kind { get; } = kind;

            public int Count { get; set; }

            public int? FanOut { get; set; }

            public string? Child { get; set; }

            public bool Live { get; set; }
        }
    }
}
