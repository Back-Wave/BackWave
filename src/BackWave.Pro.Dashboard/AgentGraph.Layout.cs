using System.Globalization;

namespace BackWave.Pro.Dashboard;

internal sealed record PlacedNode(GraphNode Node, double X, double Y, double Width, double Height)
{
    public double CenterX => X + Width / 2;

    public double CenterY => Y + Height / 2;
}

internal sealed record PlacedEdge(GraphEdge Edge, string Path, double LabelX, double LabelY, bool Back);

internal sealed record AgentGraphLayout(double Width, double Height, IReadOnlyList<PlacedNode> Nodes, IReadOnlyList<PlacedEdge> Edges);

internal static partial class AgentGraph
{
    private const double NodeWidth = 150;
    public const int NodeCaptionChars = 14;
    private const double NodeHeight = 58;
    private const double GateSize = 44;
    private const double TerminalSize = 28;
    public const double TerminalLabelWidth = 44;
    public const double TerminalLabelHeight = 14;
    private const double TerminalLabelGap = 4;
    public const double GateCaptionHalfWidth = 80;
    public const double GateCaptionGap = 4;
    public const double GateCaptionHeight = 29;
    private const double CountOverhang = 10;
    private const double NodePitch = 235;
    private const double GatePitch = 165;
    private const double StartX = 30;
    private const double StartToFirst = 120;
    private const double LastToEnd = 135;
    private const double RowPitch = 130;
    private const double FirstRowY = 120;
    private const double LabelCharWidth = 6.3;
    private const double LabelPadding = 8;
    private const double LoopOffset = 40;
    private const double LoopFoot = 26;
    private const double LoopReach = 40;
    private const double LoopHeight = 52;
    private const double LoopLaneWiden = 6;
    private const double LoopLaneRise = 10;
    private const double LabelLine = 13.5;
    private const double LabelRise = 7;
    private const double RowGapDrop = 72;
    private const double GapLane = 10;
    private const double CornerRadius = 12;

    public static AgentGraphLayout Layout(AgentGraphModel model)
    {
        var order = model.Nodes.Select(n => n.Key).ToList();
        var rank = order.Select((k, i) => (k, i)).ToDictionary(p => p.k, p => p.i);
        var edges = model.Edges.Where(e => rank.ContainsKey(e.From) && rank.ContainsKey(e.To)).ToList();
        var back = BackEdges(order, edges);
        var column = Columns(order, edges, back);

        var inner = order.Where(k => k is not (GraphKey.Start or GraphKey.End)).ToList();
        var columns = inner.GroupBy(k => column[k]).OrderBy(g => g.Key).Select(g => g.OrderBy(k => rank[k]).ToList()).ToList();
        var centerX = new Dictionary<GraphKey, double>();
        var row = new Dictionary<GraphKey, int>();
        var x = StartX + StartToFirst;
        for (var c = 0; c < columns.Count; c++)
        {
            if (c > 0)
            {
                x += Pitch(columns[c - 1], columns[c], edges.Where(e => !back.Contains(e)));
            }
            for (var r = 0; r < columns[c].Count; r++)
            {
                centerX[columns[c][r]] = x;
                row[columns[c][r]] = r;
            }
        }
        foreach (var key in order.Where(k => k is GraphKey.Start or GraphKey.End))
        {
            centerX[key] = key is GraphKey.Start ? StartX : (columns.Count == 0 ? StartX + StartToFirst : x) + LastToEnd;
            row[key] = 0;
        }

        var lift = edges.Where(back.Contains).Select(e => BackLift(centerX[e.From] - centerX[e.To])).DefaultIfEmpty(0).Max();
        var loops = edges.Where(e => e.From == e.To).GroupBy(e => e.From).Select(g => g.Count()).DefaultIfEmpty(0).Max();
        var top = Math.Max(FirstRowY, NodeHeight / 2 + Math.Max(lift, loops == 0 ? 0 : LoopLabelY(loops - 1, loops) + 10.5) + 4);
        var lowestRow = row.Values.DefaultIfEmpty(0).Max();
        var twins = edges.Where((e, i) => e.From != e.To && edges.Take(i).Any(o => o.From == e.From && o.To == e.To)).ToHashSet();
        var skips = edges.Where(e => twins.Contains(e) ? e.From is not GraphKey.Gate : !back.Contains(e) && IsSkip(e, centerX, row)).ToHashSet();
        var drop = skips.Select(e => SkipDrop(Math.Abs(centerX[e.To] - centerX[e.From]), row[e.From] == lowestRow)).DefaultIfEmpty(0).Max();

        var placed = order.Select(k => Place(model.Nodes[rank[k]], centerX[k], top + row[k] * RowPitch)).ToList();
        var at = placed.ToDictionary(p => p.Node.Key);
        var grid = new Grid(placed, top, lowestRow);
        var drawn = edges
            .Select(e => twins.Contains(e) && e.From is GraphKey.Gate
                ? UnderCaption(e, at[e.From], at[e.To])
                : Draw(e, at[e.From], at[e.To], grid, back.Contains(e) && !twins.Contains(e), skips.Contains(e), LoopOf(e, edges, back)))
            .ToList();

        var bottomRow = placed.Max(p => p.CenterY);
        var below = placed.Any(p => p.Node.Key is GraphKey.Gate && p.CenterY == bottomRow) ? 72 : 52;
        var height = Math.Max(
            bottomRow + Math.Max(below, skips.Count == 0 ? 0 : NodeHeight / 2 + drop + 8),
            drawn.Where(e => e.Edge.Label.Length > 0).Select(e => e.LabelY + 8).DefaultIfEmpty(0).Max());
        var width = placed.Select(RightOf)
            .Concat(drawn.Select(e => e.LabelX + e.Edge.Label.Length * LabelCharWidth / 2))
            .Max();
        return new AgentGraphLayout(width, height, placed, drawn);
    }

    public static double TerminalLabelTop(PlacedNode terminal) => terminal.Y - TerminalLabelGap - TerminalLabelHeight;

    private static double RightOf(PlacedNode placed) => placed.Node switch
    {
        { Key: GraphKey.Start or GraphKey.End } => placed.CenterX + TerminalLabelWidth / 2,
        { Key: GraphKey.Gate } => placed.CenterX + GateCaptionHalfWidth,
        { Visits: > 1 } => placed.X + placed.Width + CountOverhang,
        _ => placed.X + placed.Width,
    };

    private static HashSet<GraphEdge> BackEdges(IReadOnlyList<GraphKey> order, IReadOnlyList<GraphEdge> edges)
    {
        var outOf = order.ToDictionary(k => k, k => edges.Where(e => e.From == k && e.To != k).ToList());
        var state = order.ToDictionary(k => k, _ => 0);
        var back = new HashSet<GraphEdge>();
        foreach (var root in order)
        {
            if (state[root] != 0)
            {
                continue;
            }
            var stack = new Stack<(GraphKey Node, int Next)>();
            stack.Push((root, 0));
            state[root] = 1;
            while (stack.Count > 0)
            {
                var (node, next) = stack.Pop();
                if (next == outOf[node].Count)
                {
                    state[node] = 2;
                    continue;
                }
                stack.Push((node, next + 1));
                var edge = outOf[node][next];
                if (state[edge.To] == 1)
                {
                    back.Add(edge);
                }
                else if (state[edge.To] == 0)
                {
                    state[edge.To] = 1;
                    stack.Push((edge.To, 0));
                }
            }
        }
        return back;
    }

    private static Dictionary<GraphKey, int> Columns(IReadOnlyList<GraphKey> order, IReadOnlyList<GraphEdge> edges, HashSet<GraphEdge> back)
    {
        var forward = edges.Where(e => e.From != e.To && !back.Contains(e)).ToList();
        var waiting = order.ToDictionary(k => k, k => forward.Count(e => e.To == k));
        var column = order.ToDictionary(k => k, k => k is GraphKey.Start ? 0 : 1);
        var ready = new List<GraphKey>(order.Where(k => waiting[k] == 0));
        while (ready.Count > 0)
        {
            var node = ready[0];
            ready.RemoveAt(0);
            foreach (var edge in forward.Where(e => e.From == node))
            {
                column[edge.To] = Math.Max(column[edge.To], column[node] + 1);
                if (--waiting[edge.To] == 0)
                {
                    ready.Add(edge.To);
                }
            }
        }
        return column;
    }

    private static double Pitch(IReadOnlyList<GraphKey> left, IReadOnlyList<GraphKey> right, IEnumerable<GraphEdge> forward)
    {
        var pitch = left.All(k => k is GraphKey.Gate) || right.All(k => k is GraphKey.Gate) ? GatePitch : NodePitch;
        foreach (var edge in forward.Where(e => e.Label.Length > 0 && left.Contains(e.From) && right.Contains(e.To)))
        {
            pitch = Math.Max(pitch, HalfWidth(edge.From) + HalfWidth(edge.To) + edge.Label.Length * LabelCharWidth + 2 * LabelPadding);
        }
        return pitch;
    }

    private static double HalfWidth(GraphKey key) => key switch
    {
        GraphKey.Start or GraphKey.End => TerminalSize / 2,
        GraphKey.Gate => GateSize / 2,
        _ => NodeWidth / 2,
    };

    private static PlacedNode Place(GraphNode node, double centerX, double centerY)
    {
        var width = HalfWidth(node.Key) * 2;
        var height = node.Key is GraphKey.Node ? NodeHeight : width;
        return new PlacedNode(node, centerX - width / 2, centerY - height / 2, width, height);
    }

    private static double BackLift(double span) => 70 + span * 0.06;

    private static double SkipDrop(double span, bool lowestRow) => lowestRow ? 40 + span * 0.06 : Math.Min(RowGapDrop, 40 + span * 0.06);

    private static bool IsSkip(GraphEdge edge, Dictionary<GraphKey, double> centerX, Dictionary<GraphKey, int> row)
    {
        if (edge.From == edge.To || row[edge.From] != row[edge.To])
        {
            return false;
        }
        var (left, right) = (centerX[edge.From], centerX[edge.To]);
        return centerX.Any(p => row[p.Key] == row[edge.From] && p.Value > left && p.Value < right);
    }

    private static (double Shift, int Lane, int Lanes) LoopOf(GraphEdge edge, IReadOnlyList<GraphEdge> edges, HashSet<GraphEdge> back)
    {
        if (edge.From != edge.To)
        {
            return default;
        }
        var lanes = edges.Where(e => e.From == edge.From && e.To == edge.From).ToList();
        var (lands, leaves) = (back.Any(e => e.To == edge.From), back.Any(e => e.From == edge.From));
        return (lands == leaves ? 0 : lands ? -LoopOffset : LoopOffset, lanes.IndexOf(edge), lanes.Count);
    }

    private static double LoopLabelY(int lane, int lanes) => 0.75 * (LoopHeight + LoopLaneRise * (lanes - 1)) + 5 + LabelLine * lane;

    private static PlacedEdge Draw(GraphEdge edge, PlacedNode a, PlacedNode b, Grid grid, bool back, bool skip, (double Shift, int Lane, int Lanes) loop)
    {
        var (ax, ay, bx, by) = (a.CenterX, a.CenterY, b.CenterX, b.CenterY);
        if (edge.From == edge.To)
        {
            var (y, cx) = (a.Y, ax + loop.Shift);
            var (foot, reach, rise) = (LoopFoot + LoopLaneWiden * loop.Lane, LoopReach + LoopLaneWiden * loop.Lane, y - LoopHeight - LoopLaneRise * loop.Lane);
            return new PlacedEdge(
                edge, $"M {F(cx - foot)} {F(y)} C {F(cx - reach)} {F(rise)}, {F(cx + reach)} {F(rise)}, {F(cx + foot)} {F(y)}", cx,
                y - LoopLabelY(loop.Lane, loop.Lanes), false);
        }
        if (back && (grid.RowOf(a) > 0 || grid.RowOf(b) > 0))
        {
            return BackAround(edge, a, b, grid);
        }
        if (back)
        {
            var (x1, x2) = (ax - Inset(a), bx + Inset(b));
            var (y1, y2) = (a.Y, b.Y);
            var peak = Math.Min(y1, y2) - BackLift(ax - bx);
            var (apexX, apexY) = ArcApex(x1, y1, x2, y2, peak);
            return new PlacedEdge(
                edge, $"M {F(x1)} {F(y1)} C {F(x1)} {F(peak)}, {F(x2)} {F(peak)}, {F(x2)} {F(y2)}", apexX, apexY - LabelRise, true);
        }
        if (skip)
        {
            var (x1, x2) = (ax + Inset(a), bx - Inset(b));
            var (y1, y2) = (a.Y + a.Height, b.Y + b.Height);
            var drop = SkipDrop(Math.Abs(bx - ax), grid.RowOf(a) == grid.LowestRow);
            var low = Math.Max(y1, y2) + drop;
            return new PlacedEdge(
                edge, $"M {F(x1)} {F(y1)} C {F(x1)} {F(low)}, {F(x2)} {F(low)}, {F(x2)} {F(y2)}", (x1 + x2) / 2, Math.Max(y1, y2) + drop * 0.75 + 12, false);
        }
        if (ay == by)
        {
            var (x1, x2) = (a.X + a.Width, b.X);
            return new PlacedEdge(edge, $"M {F(x1)} {F(ay)} L {F(x2)} {F(by)}", (x1 + x2) / 2, ay - 10, false);
        }
        if (bx > ax && grid.Blocks(a, b))
        {
            return Across(edge, a, b, grid);
        }
        var right = bx > ax;
        var (sx, sy) = right ? (a.X + a.Width, ay) : (ax, by > ay ? a.Y + a.Height : a.Y);
        var (ex, ey) = right ? (b.X, by) : (bx, by > ay ? b.Y : b.Y + b.Height);
        var mid = (sx + ex) / 2;
        return new PlacedEdge(edge, $"M {F(sx)} {F(sy)} C {F(mid)} {F(sy)}, {F(mid)} {F(ey)}, {F(ex)} {F(ey)}", mid, (sy + ey) / 2 - 8, false);
    }

    private static PlacedEdge UnderCaption(GraphEdge edge, PlacedNode gate, PlacedNode to)
    {
        var side = to.CenterX >= gate.CenterX ? 1 : -1;
        var lane = gate.CenterX + side * (GateCaptionHalfWidth + GapLane);
        var low = Math.Max(gate.Y + gate.Height + GateCaptionGap + GateCaptionHeight, to.Y + to.Height) + GapLane;
        var (leaveY, enter) = (gate.CenterY + gate.Height / 4, to.CenterX - side * Inset(to));
        List<(double X, double Y)> points =
            [(gate.CenterX + side * gate.Width / 4, leaveY), (lane, leaveY), (lane, low), (enter, low), (enter, to.Y + to.Height)];
        return new PlacedEdge(edge, Rounded(points), (lane + enter) / 2, low + 12, false);
    }

    private static (double X, double Y) ArcApex(double x1, double y1, double x2, double y2, double peak)
    {
        var (rise1, rise2) = (Math.Sqrt(y1 - peak), Math.Sqrt(y2 - peak));
        var t = rise1 / (rise1 + rise2);
        var x = x1 + (x2 - x1) * t * t * (3 - 2 * t);
        var y = Math.Pow(1 - t, 3) * y1 + 3 * (1 - t) * t * peak + Math.Pow(t, 3) * y2;
        return (x, y);
    }

    private static PlacedEdge BackAround(GraphEdge edge, PlacedNode a, PlacedNode b, Grid grid)
    {
        var peak = grid.Top - NodeHeight / 2 - 0.75 * BackLift(a.CenterX - b.CenterX);
        List<(double X, double Y)> points = grid.RowOf(a) == 0
            ? [(a.CenterX - Inset(a), a.Y), (a.CenterX - Inset(a), peak)]
            : [(a.X, a.CenterY), (grid.GapLeftOf(a) + GapLane, a.CenterY), (grid.GapLeftOf(a) + GapLane, peak)];
        points.AddRange(grid.RowOf(b) == 0
            ? [(b.CenterX + Inset(b), peak), (b.CenterX + Inset(b), b.Y)]
            : [(grid.GapRightOf(b) - GapLane, peak), (grid.GapRightOf(b) - GapLane, b.CenterY), (b.X + b.Width, b.CenterY)]);
        var over = points.Where(p => p.Y == peak).Select(p => p.X).ToList();
        return new PlacedEdge(edge, Rounded(points), (over.Min() + over.Max()) / 2, peak - LabelRise, true);
    }

    private static PlacedEdge Across(GraphEdge edge, PlacedNode a, PlacedNode b, Grid grid)
    {
        var lane = b.CenterY > a.CenterY ? b.CenterY - RowPitch / 2 : b.CenterY + RowPitch / 2;
        var (leave, enter) = (grid.GapRightOf(a) - GapLane, grid.GapLeftOf(b) + GapLane);
        List<(double X, double Y)> points =
            [(a.X + a.Width, a.CenterY), (leave, a.CenterY), (leave, lane), (enter, lane), (enter, b.CenterY), (b.X, b.CenterY)];
        return new PlacedEdge(edge, Rounded(points), (leave + enter) / 2, lane - LabelRise, false);
    }

    private static string Rounded(IReadOnlyList<(double X, double Y)> points)
    {
        var path = new System.Text.StringBuilder($"M {F(points[0].X)} {F(points[0].Y)}");
        for (var i = 1; i < points.Count - 1; i++)
        {
            var (from, corner, to) = (points[i - 1], points[i], points[i + 1]);
            var radius = Math.Min(CornerRadius, Math.Min(Length(from, corner), Length(corner, to)) / 2);
            var (inX, inY) = Toward(corner, from, radius);
            var (outX, outY) = Toward(corner, to, radius);
            path.Append($" L {F(inX)} {F(inY)} Q {F(corner.X)} {F(corner.Y)}, {F(outX)} {F(outY)}");
        }
        return path.Append($" L {F(points[^1].X)} {F(points[^1].Y)}").ToString();

        static double Length((double X, double Y) p, (double X, double Y) q) => Math.Abs(p.X - q.X) + Math.Abs(p.Y - q.Y);

        static (double X, double Y) Toward((double X, double Y) corner, (double X, double Y) other, double by)
            => (corner.X + Math.Sign(other.X - corner.X) * by, corner.Y + Math.Sign(other.Y - corner.Y) * by);
    }

    private static double Inset(PlacedNode node) => Math.Min(30, node.Width / 2 - 6);

    private sealed class Grid(IReadOnlyList<PlacedNode> placed, double top, int lowestRow)
    {
        private readonly List<(double Center, double Left, double Right)> _columns = [.. placed
            .GroupBy(p => p.CenterX)
            .Select(g => (g.Key, g.Min(p => p.X), g.Max(p => p.X + p.Width)))
            .OrderBy(c => c.Key)];

        public double Top { get; } = top;

        public int LowestRow { get; } = lowestRow;

        public int RowOf(PlacedNode node) => (int)Math.Round((node.CenterY - Top) / RowPitch);

        public double GapLeftOf(PlacedNode node)
        {
            var c = _columns.FindIndex(col => col.Center == node.CenterX);
            return c == 0 ? _columns[c].Left - 2 * GapLane : (_columns[c - 1].Right + _columns[c].Left) / 2;
        }

        public double GapRightOf(PlacedNode node)
        {
            var c = _columns.FindIndex(col => col.Center == node.CenterX);
            return c == _columns.Count - 1 ? _columns[c].Right + 2 * GapLane : (_columns[c].Right + _columns[c + 1].Left) / 2;
        }

        public bool Blocks(PlacedNode a, PlacedNode b)
        {
            var (low, high) = (Math.Min(a.CenterY, b.CenterY), Math.Max(a.CenterY, b.CenterY));
            return placed.Any(p => p.CenterX > a.CenterX && p.CenterX < b.CenterX && p.CenterY >= low && p.CenterY <= high);
        }
    }

    private static string F(double value) => (value == 0 ? 0 : Math.Round(value, 2)).ToString("0.##", CultureInfo.InvariantCulture);
}
