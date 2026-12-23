using BackWave.Monitor;
using BackWave.Pro;
using BackWave.Storage;

namespace BackWave.Pro.Dashboard;

internal static class WorkflowGraphLayout
{
    // The node box and the gaps between boxes, in CSS pixels at scale 1. The client script scales
    // the whole canvas, so these are just the intrinsic geometry.
    public const double NodeWidth = 224;
    public const double NodeHeight = 68;
    public const double LayerGapRight = 72;
    public const double LayerGapDown = 56;
    public const double SlotGap = 28;
    public const double Padding = 28;

    public sealed record Node(JobSnapshot Member, int Layer, int Slot, double X, double Y);

    public sealed record Edge(Guid Parent, Guid Child, double X1, double Y1, double X2, double Y2, bool Pending);

    public sealed record Result(IReadOnlyList<Node> Nodes, IReadOnlyList<Edge> Edges, double Width, double Height, bool FlowsDown);

    public static Result Compute(WorkflowView workflow)
    {
        var ordered = TopologicalOrder(workflow);
        if (ordered.Count == 0)
        {
            return new Result([], [], Padding * 2, Padding * 2, FlowsDown: false);
        }

        var byId = ordered.ToDictionary(m => m.JobId);
        var parents = ParentsByChild(workflow.Edges, byId.Keys);

        // Longest-path layering: a node's layer is one past its deepest parent. `ordered` is
        // topological, so every parent's depth is already settled when we reach the child.
        var depth = new Dictionary<Guid, int>(ordered.Count);
        foreach (var member in ordered)
        {
            var parentDepth = -1;
            if (parents.TryGetValue(member.JobId, out var ps))
            {
                foreach (var p in ps)
                {
                    if (depth.TryGetValue(p, out var d) && d > parentDepth) parentDepth = d;
                }
            }
            depth[member.JobId] = parentDepth + 1;
        }

        // Slot index within each layer, in topological order, so siblings stack stably.
        var layerSize = new Dictionary<int, int>();
        var nodes = new List<Node>(ordered.Count);
        foreach (var member in ordered)
        {
            var layer = depth[member.JobId];
            var slot = layerSize.TryGetValue(layer, out var c) ? c : 0;
            layerSize[layer] = slot + 1;
            nodes.Add(new Node(member, layer, slot, 0, 0)); // positions filled below once heights are known
        }

        var layers = depth.Values.Max() + 1;
        var widestLayer = layerSize.Values.Max();
        var flowsDown = PaddedSpan(widestLayer, NodeWidth, SlotGap) < PaddedSpan(layers, NodeWidth, LayerGapRight);
        var (alongNode, alongGap, acrossNode) = flowsDown
            ? (NodeHeight, LayerGapDown, NodeWidth)
            : (NodeWidth, LayerGapRight, NodeHeight);
        var alongExtent = PaddedSpan(layers, alongNode, alongGap);
        var acrossExtent = PaddedSpan(widestLayer, acrossNode, SlotGap);
        double CentredLayerStart(int layer) => Padding + (acrossExtent - PaddedSpan(layerSize[layer], acrossNode, SlotGap)) / 2;

        var positioned = new List<Node>(nodes.Count);
        var originById = new Dictionary<Guid, (double X, double Y)>(nodes.Count);
        foreach (var n in nodes)
        {
            var along = Padding + n.Layer * (alongNode + alongGap);
            var across = CentredLayerStart(n.Layer) + n.Slot * (acrossNode + SlotGap);
            var (x, y) = flowsDown ? (across, along) : (along, across);
            positioned.Add(n with { X = x, Y = y });
            originById[n.Member.JobId] = (x, y);
        }

        var edges = new List<Edge>(workflow.Edges.Count);
        foreach (var e in workflow.Edges)
        {
            if (!originById.TryGetValue(e.Parent, out var p) || !originById.TryGetValue(e.Child, out var c))
            {
                continue;
            }
            var pending = byId[e.Child].State == JobState.AwaitingParent;
            edges.Add(flowsDown
                ? new Edge(e.Parent, e.Child, p.X + NodeWidth / 2, p.Y + NodeHeight, c.X + NodeWidth / 2, c.Y, pending)
                : new Edge(e.Parent, e.Child, p.X + NodeWidth, p.Y + NodeHeight / 2, c.X, c.Y + NodeHeight / 2, pending));
        }

        var (width, height) = flowsDown ? (acrossExtent, alongExtent) : (alongExtent, acrossExtent);
        return new Result(positioned, edges, width, height, flowsDown);
    }

    private static double PaddedSpan(int count, double box, double gap) => Padding * 2 + count * box + (count - 1) * gap;

    /// <summary>The structural parents (the edge Parent ends) keyed by child — the "depends on" set.</summary>
    private static Dictionary<Guid, List<Guid>> ParentsByChild(IReadOnlyList<WorkflowEdge> edges, IEnumerable<Guid> members)
    {
        var known = members.ToHashSet();
        var map = new Dictionary<Guid, List<Guid>>();
        foreach (var e in edges)
        {
            if (!known.Contains(e.Child) || !known.Contains(e.Parent)) continue;
            (map.TryGetValue(e.Child, out var list) ? list : map[e.Child] = []).Add(e.Parent);
        }
        return map;
    }

    // Acyclicity is validated at enqueue time (ADR 0023), so the workflow is a DAG by construction.
    /// <summary>Members in dependency order (parents before children) via a stable topological sort over the
    /// structural edges; ties keep the Monitor's member order. A DAG by construction, so the sort always
    /// terminates; any member not reached still appears, never dropped.</summary>
    private static IReadOnlyList<JobSnapshot> TopologicalOrder(WorkflowView workflow)
    {
        var byId = workflow.Members.ToDictionary(m => m.JobId);
        var memberEdges = workflow.Edges.Where(e => byId.ContainsKey(e.Parent) && byId.ContainsKey(e.Child)).ToList();
        var remainingParents = workflow.Members.ToDictionary(m => m.JobId, _ => 0);
        foreach (var e in memberEdges)
        {
            remainingParents[e.Child]++;
        }
        var childrenOf = memberEdges
            .GroupBy(e => e.Parent)
            .ToDictionary(g => g.Key, g => g.Select(e => e.Child).ToList());

        var ready = new Queue<JobSnapshot>(workflow.Members.Where(m => remainingParents[m.JobId] == 0));
        var ordered = new List<JobSnapshot>(workflow.Members.Count);
        var placed = new HashSet<Guid>();
        while (ready.Count > 0)
        {
            var node = ready.Dequeue();
            ordered.Add(node);
            placed.Add(node.JobId);
            if (!childrenOf.TryGetValue(node.JobId, out var children)) continue;
            foreach (var child in children)
            {
                if (--remainingParents[child] == 0 && byId.TryGetValue(child, out var snapshot))
                {
                    ready.Enqueue(snapshot);
                }
            }
        }
        foreach (var member in workflow.Members)
        {
            if (!placed.Contains(member.JobId)) ordered.Add(member);
        }
        return ordered;
    }
}
