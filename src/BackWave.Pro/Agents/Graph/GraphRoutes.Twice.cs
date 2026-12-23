using System.Text;
using System.Text.Json;

namespace BackWave.Pro.Agents;

internal static partial class GraphRoutes
{
    // A reason shows at most this many characters of each answer, from a little before where the two differ, so that a
    // large state still fits in the output of the slot that fails.
    private const int Shown = 1_000;

    private static string? Disagreement(string subject, string first, string second)
    {
        if (first == second)
        {
            return null;
        }
        var differs = first.AsSpan().CommonPrefixLength(second);
        var start = Math.Max(0, Math.Min(differs - Shown / 2, Math.Max(first.Length, second.Length) - Shown));
        return $"{subject} gave two different answers: {Excerpt(first, start)} and {Excerpt(second, start)}. It must read only what it " +
            "is given. Move a read of anything else, such as a static field, a clock, or a random number, into a step that writes the " +
            "value into the state.";
    }

    private static string Excerpt(string answer, int start)
    {
        var end = Math.Min(answer.Length, start + Shown);
        if (start > 0 && char.IsLowSurrogate(answer[start]))
        {
            start++;
        }
        if (end < answer.Length && char.IsHighSurrogate(answer[end - 1]))
        {
            end--;
        }
        return $"{(start > 0 ? "..." : "")}{answer[start..end]}{(end < answer.Length ? "..." : "")}";
    }

    private static string Answer<TState>(NodeResult<TState> result, AgentContext context) => result switch
    {
        NodeResult<TState>.Continue next => $"continue to '{next.Node}'{Passes(next.Cursor)} with {Text(next.Serialized, next.State, context)}",
        NodeResult<TState>.Complete complete => $"complete with {Text(complete.Serialized, complete.State, context)}",
        NodeResult<TState>.Fail fail => $"fail with \"{fail.Reason}\"",
        NodeResult<TState>.Delay delay => $"delay {(delay.For is { } span ? span.ToString() : $"until {delay.Until:O}")}, then {Answer(delay.Then, context)}",
        NodeResult<TState>.Suspend suspend =>
            $"wait for '{suspend.WaitKey}'{(suspend.Timeout is { } timeout ? $" up to {timeout}" : "")} with {Text(null, suspend.State, context)}",
        NodeResult<TState>.Effect effect => $"propose {effect.Name} {effect.Parameters(context.Strict!).GetRawText()}, then {Answer(effect.Then, context)}",
        NodeResult<TState>.StartChild child => $"start {child.Agent.Name} with {ChildText(child, context)}, then {Answer(child.Then, context)}",
        NodeResult<TState>.FanOut fanOut =>
            $"fan out to {string.Join(", ", fanOut.Branches.Select(branch => $"{branch.Key} ({Answer(branch.Value, context)})"))}, then {Answer(fanOut.Then, context)}",
        _ => throw new InvalidOperationException($"Unknown node result {result.GetType().Name}."),
    };

    private static string Passes(RouteCursor cursor) => cursor == RouteCursor.Empty ? "" : $" at passes {cursor}";

    private static string Text<TState>(byte[]? serialized, TState state, AgentContext context)
        => Encoding.UTF8.GetString(serialized ?? JsonSerializer.SerializeToUtf8Bytes(state, TypeInfo<TState>(context)));

    private static string ChildText<TState>(NodeResult<TState>.StartChild child, AgentContext context)
        => Encoding.UTF8.GetString(child.Serialize(context.Catalog!.Find(child.Agent)!));
}
