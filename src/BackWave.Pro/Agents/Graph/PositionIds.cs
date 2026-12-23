using System.Text;

namespace BackWave.Pro.Agents;

/// <summary>
/// The rule for a graph position's id, and the id a step type gives. An id is a wire identity: a parked run
/// stores the id of its next position, so renaming a step type renames its default id. A fragment or an include
/// puts its name and a <see cref="Separator"/> before the ids inside it, so an id is one or more names joined by
/// <see cref="Separator"/>, and each name follows <see cref="IsValid"/>.
/// </summary>
internal static class PositionIds
{
    /// <summary>The longest id, its prefixes included.</summary>
    public const int MaxLength = NodeResult<object>.FanOut.MaxBranchNameLength;

    /// <summary>What joins the prefix of a fragment or an include to the ids inside it.</summary>
    public const char Separator = '/';

    /// <summary>The routing position a graph that starts with a decision starts at. It runs no step.</summary>
    public const string Start = "start";

    /// <summary>
    /// The id of <paramref name="step"/>: its name without generic arity and without one <c>Node</c> or
    /// <c>Step</c> suffix, in kebab case, with a run of capitals kept together (<c>GenerateReportNode</c> is
    /// <c>generate-report</c>, <c>ThinkStep</c> is <c>think</c>, <c>HTTPFetchNode</c> is <c>http-fetch</c>).
    /// Only the last suffix drops, so <c>ThinkStepNode</c> is <c>think-step</c>, and a name that is only the
    /// suffix keeps it, so <c>Step</c> is <c>step</c>.
    /// </summary>
    public static string Of(Type step)
    {
        var name = TypeName(step);
        foreach (var suffix in (ReadOnlySpan<string>)["Node", "Step"])
        {
            if (name.Length > suffix.Length && name.EndsWith(suffix, StringComparison.Ordinal))
            {
                name = name[..^suffix.Length];
                break;
            }
        }
        var id = new StringBuilder(name.Length + 4);
        for (var i = 0; i < name.Length; i++)
        {
            var c = name[i];
            if (i > 0 && char.IsUpper(c) && (char.IsLower(name[i - 1]) || char.IsDigit(name[i - 1])
                || (char.IsUpper(name[i - 1]) && i + 1 < name.Length && char.IsLower(name[i + 1]))))
            {
                id.Append('-');
            }
            id.Append(char.ToLowerInvariant(c));
        }
        return id.ToString();
    }

    /// <summary>The name of <paramref name="type"/> without its generic arity, as a chart shows it.</summary>
    public static string TypeName(Type type) => type.Name.IndexOf('`') is var tick and >= 0 ? type.Name[..tick] : type.Name;

    /// <summary>
    /// True when <paramref name="id"/> is a valid name: the id of a position outside every fragment and include,
    /// a position's own name inside one, a fragment's name, or an include's prefix. It is 1 to <see cref="MaxLength"/>
    /// characters of ASCII letters, digits, <c>-</c>, and <c>_</c>, starting with a letter.
    /// </summary>
    public static bool IsValid(string id)
        => id.Length is > 0 and <= MaxLength && char.IsAsciiLetter(id[0]) && id.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');

    /// <summary>The rule <see cref="IsValid"/> checks, as a sentence.</summary>
    public static readonly string Rule = $"An id is 1 to {MaxLength} characters of ASCII letters, digits, '-', and '_', and starts with a letter.";
}
