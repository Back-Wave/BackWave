using System.Collections;
using System.Diagnostics.CodeAnalysis;

namespace BackWave.Pro.Agents;

/// <summary>
/// The immutable key/value pairs an app attaches to a run when it starts it, for example
/// <c>tenant=acme</c>. Controls, budgets, and policies find a run by them. A run's attributes never change.
/// <para>
/// At most <see cref="MaxPairs"/> pairs, one value per key. A key is 1 to <see cref="MaxKeyLength"/>
/// characters of <c>[a-z][a-z0-9_.-]*</c>, so it can never start with <c>$</c>, which BackWave reserves.
/// A value is 1 to <see cref="MaxValueLength"/> visible ASCII characters (<c>!</c> to <c>~</c>, no space).
/// Keys and values compare ordinally and case-sensitively.
/// </para>
/// </summary>
/// <example>
/// <code>
/// var attributes = ScopeAttributes.Empty.With("tenant", "acme").With("region", "eu-west-1");
/// await agents.StartAsync&lt;ResearchAgent, ResearchState&gt;(state, new AgentStartOptions { Attributes = attributes });
/// </code>
/// </example>
public sealed class ScopeAttributes : IReadOnlyDictionary<string, string>
{
    /// <summary>The most pairs a run can carry.</summary>
    public const int MaxPairs = 8;

    /// <summary>The longest key, in characters.</summary>
    public const int MaxKeyLength = 64;

    /// <summary>The longest value, in characters.</summary>
    public const int MaxValueLength = 128;

    /// <summary>No attributes.</summary>
    public static readonly ScopeAttributes Empty = new(new SortedDictionary<string, string>(StringComparer.Ordinal));

    private readonly SortedDictionary<string, string> _pairs;

    private ScopeAttributes(SortedDictionary<string, string> pairs) => _pairs = pairs;

    /// <summary>These attributes plus <paramref name="key"/> = <paramref name="value"/>.</summary>
    /// <param name="key">A key these attributes do not hold yet.</param>
    /// <param name="value">Its value.</param>
    /// <returns>New attributes; this instance is unchanged.</returns>
    /// <exception cref="ArgumentException">
    /// The key or the value breaks the rules above, the key is already present, or the result would hold
    /// more than <see cref="MaxPairs"/> pairs.
    /// </exception>
    public ScopeAttributes With(string key, string value)
    {
        RequireKey(key);
        RequireValue(key, value);
        if (_pairs.ContainsKey(key))
        {
            throw new ArgumentException($"The scope attribute '{key}' is already set. A key holds one value.", nameof(key));
        }
        if (_pairs.Count == MaxPairs)
        {
            throw new ArgumentException($"A run holds at most {MaxPairs} scope attributes; '{key}' would be the {MaxPairs + 1}th.", nameof(key));
        }
        return new ScopeAttributes(new SortedDictionary<string, string>(_pairs, StringComparer.Ordinal) { [key] = value });
    }

    /// <summary>Attributes holding every pair of <paramref name="pairs"/>.</summary>
    /// <param name="pairs">The pairs, each key once.</param>
    /// <returns>The attributes.</returns>
    /// <exception cref="ArgumentException">A pair breaks the rules above.</exception>
    public static ScopeAttributes From(IEnumerable<KeyValuePair<string, string>> pairs)
    {
        ArgumentNullException.ThrowIfNull(pairs);
        return pairs.Aggregate(Empty, (attributes, pair) => attributes.With(pair.Key, pair.Value));
    }

    /// <summary>
    /// These attributes, inherited, plus every pair of <paramref name="additions"/>, as a child run gets them. A
    /// pair these attributes already hold with the same value changes nothing.
    /// </summary>
    /// <param name="additions">The pairs to add.</param>
    /// <returns>New attributes; this instance is unchanged.</returns>
    /// <exception cref="ArgumentException">
    /// An addition gives a key these attributes hold another value, or the result would hold more than
    /// <see cref="MaxPairs"/> pairs.
    /// </exception>
    public ScopeAttributes Extend(ScopeAttributes additions)
    {
        ArgumentNullException.ThrowIfNull(additions);
        var extended = this;
        foreach (var (key, value) in additions)
        {
            if (!_pairs.TryGetValue(key, out var inherited))
            {
                extended = extended.With(key, value);
            }
            else if (inherited != value)
            {
                throw new ArgumentException(
                    $"The scope attribute '{key}' is inherited as '{inherited}', and a child run cannot change it to '{value}'.", nameof(additions));
            }
        }
        return extended;
    }

    /// <summary>The attributes a run's seed recorded at start, taken as they are: they were checked then.</summary>
    internal static ScopeAttributes FromSeed(IReadOnlyDictionary<string, string> pairs)
    {
        var sorted = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (var (key, value) in pairs)
        {
            sorted.Add(key, value);
        }
        return new ScopeAttributes(sorted);
    }

    /// <inheritdoc/>
    public string this[string key] => _pairs[key];

    /// <inheritdoc/>
    public IEnumerable<string> Keys => _pairs.Keys;

    /// <inheritdoc/>
    public IEnumerable<string> Values => _pairs.Values;

    /// <inheritdoc/>
    public int Count => _pairs.Count;

    /// <inheritdoc/>
    public bool ContainsKey(string key) => _pairs.ContainsKey(key);

    /// <inheritdoc/>
    public bool TryGetValue(string key, [MaybeNullWhen(false)] out string value) => _pairs.TryGetValue(key, out value);

    /// <inheritdoc/>
    public IEnumerator<KeyValuePair<string, string>> GetEnumerator() => _pairs.GetEnumerator();

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

    /// <summary>True when <paramref name="value"/> is 1 to <see cref="MaxValueLength"/> visible ASCII characters.</summary>
    internal static bool IsValue(string? value)
        => value is { Length: > 0 and <= MaxValueLength } && value.All(c => c is >= '!' and <= '~');

    internal static void RequireKey(string key)
    {
        var valid = key is { Length: > 0 and <= MaxKeyLength }
            && key[0] is >= 'a' and <= 'z'
            && key.All(c => c is (>= 'a' and <= 'z') or (>= '0' and <= '9') or '_' or '.' or '-');
        if (!valid)
        {
            throw new ArgumentException(
                $"The scope attribute key '{key}' is not valid. A key is 1 to {MaxKeyLength} characters of " +
                "[a-z][a-z0-9_.-]*; it cannot start with '$', which BackWave reserves.", nameof(key));
        }
    }

    internal static void RequireValue(string key, string value)
    {
        if (!IsValue(value))
        {
            throw new ArgumentException(
                $"The value of scope attribute '{key}' is not valid. A value is 1 to {MaxValueLength} visible " +
                "ASCII characters, '!' to '~', with no space.", nameof(value));
        }
    }
}
