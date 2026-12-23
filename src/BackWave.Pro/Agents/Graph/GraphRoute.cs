using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

namespace BackWave.Pro.Agents;

/// <summary>
/// The state a route reads, and the bytes the slot commits for it. <see cref="Bytes"/> is null when the slot
/// serializes <see cref="State"/> itself: the route reads no state, or <see cref="State"/> is the run's input,
/// which was just deserialized from the stored bytes.
/// </summary>
internal readonly record struct Committed<TState>(TState State, byte[]? Bytes);

/// <summary>
/// The decision a graph makes after a position, as data: run a position, end the run, or choose by the state.
/// Each kind takes itself over the committed state and the cursor, and names its own edges, so the lowering and
/// the edges of the graph cannot disagree. A construct that needs a new kind adds it as a nested record in a file
/// of its own.
/// </summary>
internal abstract partial record GraphRoute<TState>
{
    private GraphRoute()
    {
    }

    /// <summary>The route that completes the run with the committed state.</summary>
    public static readonly GraphRoute<TState> End = new Complete();

    /// <summary>True when taking the route reads the state, so it must read a fresh copy of the committed bytes.</summary>
    public virtual bool ReadsState => false;

    /// <summary>The node result this route decides for <paramref name="committed"/>, carrying <paramref name="cursor"/> on.</summary>
    public abstract NodeResult<TState> Take(Committed<TState> committed, RouteCursor cursor);

    /// <summary>The edges from <paramref name="from"/> that this route can take, the first one labeled <paramref name="label"/>.</summary>
    public abstract IEnumerable<GraphEdge> Edges(string from, string? label);

    public virtual string? NonPositionTarget => "something other than a position";

    public virtual string Subject(string at) => $"The route after {at}";

    /// <summary>Run <see cref="Position"/> next.</summary>
    public sealed record To(string Position) : GraphRoute<TState>
    {
        public override NodeResult<TState> Take(Committed<TState> committed, RouteCursor cursor)
            => new NodeResult<TState>.Continue(Position, committed) { Cursor = cursor };

        public override IEnumerable<GraphEdge> Edges(string from, string? label) => [new(from, Position, label)];

        public override string? NonPositionTarget => null;
    }

    /// <summary>End the run as completed.</summary>
    public sealed record Complete : GraphRoute<TState>
    {
        public override NodeResult<TState> Take(Committed<TState> committed, RouteCursor cursor) => new NodeResult<TState>.Complete(committed);

        public override IEnumerable<GraphEdge> Edges(string from, string? label) => [new(from, GraphRoutes.Completed, label)];

        public override string NonPositionTarget => "the end of the run";
    }

    /// <summary>End the run as failed, for the reason the state gives.</summary>
    public sealed record Fail(Func<TState, string> Reason) : GraphRoute<TState>
    {
        public override bool ReadsState => true;

        public override NodeResult<TState> Take(Committed<TState> committed, RouteCursor cursor) => new NodeResult<TState>.Fail(Reason(committed.State));

        public override IEnumerable<GraphEdge> Edges(string from, string? label) => [new(from, GraphRoutes.Failed, label)];

        public override string NonPositionTarget => "a Fail(...) that ends the run";
    }

    /// <summary>
    /// Take the first arm whose condition holds, or <see cref="Otherwise"/> when none does. <see cref="Point"/>
    /// names the choice point in the graph's edges.
    /// </summary>
    public sealed record Choice(GraphPoint Point, IReadOnlyList<Arm> Arms, GraphRoute<TState> Otherwise) : GraphRoute<TState>
    {
        public override bool ReadsState => true;

        public override NodeResult<TState> Take(Committed<TState> committed, RouteCursor cursor)
            => Chosen(committed.State).Take(committed, cursor);

        public override IEnumerable<GraphEdge> Edges(string from, string? label) =>
        [
            new(from, Point.Id, label),
            .. Arms.SelectMany(arm => arm.Then.Edges(Point.Id, arm.Label)),
            .. Otherwise.Edges(Point.Id, "otherwise"),
        ];

        public override string? NonPositionTarget => Arms.Select(arm => arm.Then).Append(Otherwise).Select(then => then.NonPositionTarget).FirstOrDefault(what => what is not null);

        private GraphRoute<TState> Chosen(TState state)
        {
            foreach (var arm in Arms)
            {
                if (arm.Condition(state))
                {
                    return arm.Then;
                }
            }
            return Otherwise;
        }
    }

    /// <summary>One arm of a <see cref="Choice"/>.</summary>
    public sealed record Arm(Func<TState, bool> Condition, string Label, GraphRoute<TState> Then);
}

/// <summary>One labeled edge of a graph, from a position or a choice point to what follows it.</summary>
internal sealed record GraphEdge(string From, string To, string? Label);

/// <summary>Takes a graph's routes over committed state, and reads their edges.</summary>
internal static partial class GraphRoutes
{
    // Ids that are not positions. Each holds a character a position id cannot, so none collides with one.
    public const string Completed = AgentTopology.Completed;
    public const string Failed = AgentTopology.Failed;

    /// <summary>
    /// Routes after the step at <paramref name="position"/> returned <paramref name="state"/>. A route that reads
    /// the state reads a copy deserialized from the bytes the slot commits, so a member the serializer skips
    /// reads as stored.
    /// </summary>
    public static NodeResult<TState> After<TState>(string position, GraphRoute<TState> route, TState state, AgentContext context)
    {
        if (!route.ReadsState)
        {
            return route.Take(new Committed<TState>(state, null), context.Cursor);
        }
        var json = TypeInfo<TState>(context);
        var bytes = JsonSerializer.SerializeToUtf8Bytes(state, json);
        return Route(position, route, new Committed<TState>(JsonSerializer.Deserialize(bytes, json)!, bytes), context);
    }

    // Under the test harness, the first take is a worker's one take, and the second reads a copy made before the first.
    // The first answer is written down before the second take, so a second take that changes what the first returned
    // shows as a difference instead of reaching the commit.
    public static NodeResult<TState> Route<TState>(string position, GraphRoute<TState> route, Committed<TState> committed, AgentContext context)
    {
        if (!context.RunsRoutesTwice || !route.ReadsState)
        {
            return Take(position, route, committed, context.Cursor);
        }
        var json = TypeInfo<TState>(context);
        var copy = JsonSerializer.Deserialize(committed.Bytes ?? JsonSerializer.SerializeToUtf8Bytes(committed.State, json), json)!;
        var first = Take(position, route, committed, context.Cursor);
        var firstAnswer = Answer(first, context);
        var second = Take(position, route, committed with { State = copy }, context.Cursor);
        return Disagreement(route.Subject($"'{position}'"), firstAnswer, Answer(second, context)) is { } reason
            ? new NodeResult<TState>.Fail(reason)
            : first;
    }

    private static NodeResult<TState> Take<TState>(string position, GraphRoute<TState> route, Committed<TState> committed, RouteCursor cursor)
    {
        try
        {
            return route.Take(committed, cursor);
        }
        catch (Exception e)
        {
            return new NodeResult<TState>.Fail(
                $"{route.Subject($"position '{position}'")} threw, and the run fails without a retry, because a route reads only the committed state. {e.GetType().Name}: {e.Message}");
        }
    }

    /// <summary>
    /// <paramref name="span"/> in the largest unit that measures it whole, for an edge's label: <c>2 days</c>,
    /// <c>90 minutes</c>, <c>1 second</c>. A span with a fraction of a millisecond reads in the constant format.
    /// </summary>
    public static string Describe(TimeSpan span)
    {
        foreach (var (unit, ticks) in (ReadOnlySpan<(string, long)>)
            [("day", TimeSpan.TicksPerDay), ("hour", TimeSpan.TicksPerHour), ("minute", TimeSpan.TicksPerMinute),
                ("second", TimeSpan.TicksPerSecond), ("millisecond", TimeSpan.TicksPerMillisecond)])
        {
            if (span.Ticks % ticks == 0 && span.Ticks != 0)
            {
                var count = span.Ticks / ticks;
                return count is 1 or -1 ? $"{count} {unit}" : $"{count} {unit}s";
            }
        }
        return span == TimeSpan.Zero ? "0 seconds" : span.ToString("c", System.Globalization.CultureInfo.InvariantCulture);
    }

    public static string OneLine(string? text) => string.Join(' ', (text ?? "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

    private static JsonTypeInfo<TState> TypeInfo<TState>(AgentContext context)
        => (JsonTypeInfo<TState>)context.Json!.GetTypeInfo(typeof(TState));
}
