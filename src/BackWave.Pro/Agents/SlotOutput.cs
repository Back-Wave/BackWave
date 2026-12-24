using System.Collections.Immutable;
using System.Text.Json;
using System.Text.Json.Serialization;
using BackWave.Storage;

namespace BackWave.Pro.Agents;

/// <summary>
/// What a slot committed as its Job Output: the node it ran and that node's decision, or what a
/// pass-through slot appended. States go by address. The successors and the run status are read only from
/// this committed output.
/// </summary>
[JsonPolymorphic(TypeDiscriminatorPropertyName = "kind")]
[JsonDerivedType(typeof(Continued), "continued")]
[JsonDerivedType(typeof(Completed), "completed")]
[JsonDerivedType(typeof(Failed), "failed")]
[JsonDerivedType(typeof(FannedOut), "fannedOut")]
[JsonDerivedType(typeof(Delayed), "delayed")]
[JsonDerivedType(typeof(Forked), "forked")]
[JsonDerivedType(typeof(Released), "released")]
[JsonDerivedType(typeof(Suspended), "suspended")]
[JsonDerivedType(typeof(Held), "held")]
[JsonDerivedType(typeof(Ended), "ended")]
[JsonDerivedType(typeof(Paused), "paused")]
[JsonDerivedType(typeof(Proposed), "proposed")]
[JsonDerivedType(typeof(Governed), "governed")]
[JsonDerivedType(typeof(AwaitingApproval), "awaitingApproval")]
[JsonDerivedType(typeof(Spawning), "spawning")]
[JsonDerivedType(typeof(RolledOver), "rolledOver")]
internal abstract record SlotOutput
{
    /// <summary>The node executions the run started up to and with this slot.</summary>
    public int Nodes { get; init; }

    /// <summary>The node executions the run started before the segment this slot is in.</summary>
    public int SegmentStart { get; init; }

    /// <summary>
    /// The version of the agent that the host which committed this output runs, so a version that has every node the
    /// output's routes name. Null for an output that a control or a limit ended the run with (<see cref="Ended"/>), one
    /// that held the run for a control, or one that rolled it over, and for one that a host before this field committed.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? RoutedBy { get; init; }

    /// <summary>
    /// The <see cref="SegmentStart"/> of a slot whose parent committed <paramref name="parent"/>: a segment's root reads the
    /// roll-over it continues from, and every other slot keeps its parent's.
    /// </summary>
    public static int SegmentStartAfter(SlotOutput? parent) => parent is RolledOver rolled ? rolled.Nodes : parent?.SegmentStart ?? 0;

    /// <summary>The rerun that a slot whose parent committed <paramref name="parent"/> runs the node of, through a delay its rerun released again.</summary>
    public static RerunLink? RerunAfter(SlotOutput? parent) => parent switch
    {
        Released released => released.Rerun,
        Paused paused => RerunAfter(paused.Resume),
        _ => null,
    };

    /// <summary>
    /// <paramref name="Node"/> continued the run at <paramref name="Next"/> with the state at <paramref name="State"/> and
    /// <paramref name="Cursor"/>, the loop passes <paramref name="Next"/> reads.
    /// </summary>
    public sealed record Continued(
        string Node, string Next, StateAddress State, [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] RouteCursor Cursor = default)
        : SlotOutput;

    /// <summary><paramref name="Node"/> ended the run, or its branch, with the state at <paramref name="State"/>.</summary>
    public sealed record Completed(string Node, StateAddress State) : SlotOutput;

    /// <summary><paramref name="Node"/> failed the run, or its branch, for <paramref name="Reason"/>. <paramref name="State"/> is the state it received.</summary>
    public sealed record Failed(string Node, StateAddress State, string Reason) : SlotOutput
    {
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
        public bool Refused { get; init; }
    }

    /// <summary><paramref name="Node"/> fanned out to <paramref name="Branches"/>, joined at <paramref name="Then"/>.</summary>
    public sealed record FannedOut(string Node, IReadOnlyList<BranchRoute> Branches, Route Then) : SlotOutput;

    /// <summary><paramref name="Node"/> delayed the run until <paramref name="Until"/>, then <paramref name="Then"/>.</summary>
    public sealed record Delayed(string Node, DateTimeOffset Until, Route Then) : SlotOutput
    {
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public TimeSpan? For { get; init; }
    }

    /// <summary>A pass-through slot appended the branches and the join of a fan-out.</summary>
    public sealed record Forked(IReadOnlyList<BranchRoute> Branches, Route Then) : SlotOutput;

    /// <summary>A pass-through slot appended the successor that runs <paramref name="Then"/>, due at <paramref name="Until"/>.</summary>
    public sealed record Released(DateTimeOffset Until, Route Then) : SlotOutput
    {
        /// <summary>For a rerun that released its delay again, the rerun whose node the successor runs.</summary>
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public RerunLink? Rerun { get; init; }
    }

    /// <summary>
    /// <paramref name="Node"/> suspended the run until a signal on <paramref name="WaitKey"/> or
    /// <paramref name="Deadline"/>, then <paramref name="Then"/> runs it again.
    /// </summary>
    public sealed record Suspended(string Node, string WaitKey, DateTimeOffset? Deadline, Route Then) : SlotOutput;

    /// <summary>A waiting slot held: it appended the delayed successor that waits on for <paramref name="WaitKey"/>.</summary>
    public sealed record Held(string WaitKey, DateTimeOffset? Deadline, Route Then) : SlotOutput;

    /// <summary>
    /// <paramref name="Node"/> proposed governed effect <paramref name="Effect"/> with <paramref name="Parameters"/>.
    /// The governed slot after it decides and dispatches the effect, then <paramref name="Then"/> runs.
    /// </summary>
    public sealed record Proposed(string Node, string Effect, JsonElement Parameters, Route Then) : SlotOutput;

    /// <summary>
    /// A governed slot decided effect <paramref name="Effect"/> of action <paramref name="ActionId"/>, the slot
    /// that proposed it: it <paramref name="Verdict"/>, for <paramref name="Reason"/> when it did not succeed,
    /// with the dispatch's result at <paramref name="Result"/> when it did. It appended the successor that runs
    /// <paramref name="Then"/>.
    /// </summary>
    public sealed record Governed(string Effect, Guid ActionId, EffectVerdict Verdict, string? Reason, StateAddress? Result, Route Then) : SlotOutput;

    /// <summary>
    /// A governed slot asked for, or still waits for, the approval of effect <paramref name="Effect"/> of action
    /// <paramref name="ActionId"/>, with <paramref name="Parameters"/> as it parsed them, the capabilities
    /// <paramref name="Required"/> it requires, and action hash <paramref name="ActionHash"/>. The slot after it
    /// waits for the answer until <paramref name="Deadline"/>, decides again, and then <paramref name="Then"/> runs.
    /// </summary>
    public sealed record AwaitingApproval(
        string Effect, Guid ActionId, JsonElement Parameters, IReadOnlyList<string> Required, string ActionHash, DateTimeOffset Deadline, Route Then)
        : SlotOutput;

    /// <summary>
    /// <paramref name="Node"/> asked for child run <paramref name="Child"/>. The slot after it starts the child, waits
    /// for its end, and then <paramref name="Then"/> runs.
    /// </summary>
    public sealed record Spawning(string Node, ChildRoute Child, Route Then) : SlotOutput;

    /// <summary>
    /// A control or a limit ended the run here, for <see cref="Reasons"/>: before the slot ran its node, or, when the
    /// slot found the run cancelled as it appended its successor, after it ran <see cref="Node"/>.
    /// </summary>
    public sealed record Ended : SlotOutput
    {
        public Ended(RunEnd end, IReadOnlyList<string> reasons, int nodes) => (End, Reasons, Nodes) = (end, reasons, nodes);

        public RunEnd End { get; }

        public IReadOnlyList<string> Reasons { get; }

        /// <summary>
        /// The node the slot ran before it found the run cancelled, or null when the run ended before the slot ran one, and
        /// for an output that a host before this field committed.
        /// </summary>
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? Node { get; init; }
    }

    /// <summary>
    /// Control <paramref name="ControlId"/> held the run here, before the slot did its work, or, at a join, held a
    /// branch the join waits for. The slot appended the successor that does that work, from <paramref name="Resume"/>,
    /// the committed output of <paramref name="From"/>, once the control is lifted or released, or once the held
    /// branch ended. Both are null when the root slot held.
    /// </summary>
    public sealed record Paused(HoldReason Reason, Guid ControlId, Guid? From, SlotOutput? Resume) : SlotOutput;

    /// <summary>
    /// The run rolled over here into segment <paramref name="Segment"/>, whose root does the work that
    /// <paramref name="Resume"/>, the committed output of <paramref name="From"/>, says comes next.
    /// </summary>
    public sealed record RolledOver(Guid Segment, Guid From, SlotOutput Resume) : SlotOutput;
}

/// <summary>How a governed effect ended.</summary>
internal enum EffectVerdict
{
    Succeeded,
    Denied,
    Unknown,
}

/// <summary>How the effect before a node ended, with the dispatch's result bytes when it succeeded.</summary>
internal sealed record EffectResult(EffectVerdict Verdict, string? Reason, ReadOnlyMemory<byte> Result);

/// <summary>How a control or a limit ended a run.</summary>
internal enum RunEnd
{
    Cancelled,
    Drained,
    LimitExceeded,
}

/// <summary>
/// A node to run, the address of the state it receives, and <paramref name="Cursor"/>, the loop passes it reads.
/// </summary>
internal sealed record Route(string Node, StateAddress State, [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] RouteCursor Cursor = default);

/// <summary>The loop passes a route commits with it: a pass number by loop name.</summary>
[JsonConverter(typeof(RouteCursorJsonConverter))]
internal readonly record struct RouteCursor
{
    private static readonly ImmutableSortedDictionary<string, int> None = ImmutableSortedDictionary.Create<string, int>(StringComparer.Ordinal);

    private readonly ImmutableSortedDictionary<string, int>? _passes;

    private RouteCursor(ImmutableSortedDictionary<string, int> passes) => _passes = passes.IsEmpty ? null : passes;

    /// <summary>The cursor of a route outside every loop.</summary>
    public static RouteCursor Empty => default;

    /// <summary>The pass number of each loop, by loop name in ordinal order.</summary>
    public IReadOnlyDictionary<string, int> Passes => _passes ?? None;

    /// <summary>The pass number of <paramref name="loop"/>, or 0 when the route is not inside it.</summary>
    public int PassOf(string loop) => _passes?.GetValueOrDefault(loop) ?? 0;

    /// <summary>This cursor with <paramref name="loop"/> at pass <paramref name="pass"/>; pass 0 leaves the loop.</summary>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="pass"/> is negative.</exception>
    public RouteCursor With(string loop, int pass) => pass switch
    {
        < 0 => throw new ArgumentOutOfRangeException(nameof(pass), pass, "A loop pass is 0 or more."),
        0 => Without(loop),
        _ => new((_passes ?? None).SetItem(loop, pass)),
    };

    /// <summary>This cursor with <paramref name="loop"/> left.</summary>
    public RouteCursor Without(string loop) => _passes is null ? this : new(_passes.Remove(loop));

    public bool Equals(RouteCursor other) => Passes.Count == other.Passes.Count && Passes.All(p => other.Passes.TryGetValue(p.Key, out var pass) && pass == p.Value);

    public override int GetHashCode() => Passes.Aggregate(0, (hash, p) => HashCode.Combine(hash, p.Key, p.Value));

    public override string ToString() => string.Join(",", Passes.Select(p => $"{p.Key}={p.Value}"));
}

internal sealed class RouteCursorJsonConverter : JsonConverter<RouteCursor>
{
    public override RouteCursor Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType != JsonTokenType.StartObject)
        {
            throw new JsonException("A route cursor is an object of loop names to pass numbers.");
        }
        var cursor = RouteCursor.Empty;
        while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
        {
            var loop = reader.GetString()!;
            reader.Read();
            cursor = cursor.With(loop, reader.GetInt32());
        }
        return cursor;
    }

    public override void Write(Utf8JsonWriter writer, RouteCursor value, JsonSerializerOptions options)
    {
        writer.WriteStartObject();
        foreach (var (loop, pass) in value.Passes)
        {
            writer.WriteNumber(loop, pass);
        }
        writer.WriteEndObject();
    }
}

/// <summary>A child run to start: its agent, the address of its initial state in the run above it, and its scope attributes in full.</summary>
internal sealed record ChildRoute(string Definition, StateAddress State, IReadOnlyDictionary<string, string> Attributes);

/// <summary>A fan-out branch: its name, and the node and state it starts with.</summary>
internal sealed record BranchRoute(string Name, string Node, StateAddress State);
