using BackWave.Pro.Agents;
using CsCheck;

namespace BackWave.Tests.Agents;

public sealed class ScopeAttributesTests
{
    public static TheoryData<string, string> Rejected => new()
    {
        { "$run", "x" },
        { "", "x" },
        { "k" + new string('a', 64), "x" },
        { "1tenant", "x" },
        { "-tenant", "x" },
        { "Tenant", "x" },
        { "the tenant", "x" },
        { "tenant:id", "x" },
        { "tenant", "" },
        { "tenant", new string('v', 129) },
        { "tenant", "acmé" },
        { "tenant", "acme corp" },
        { "tenant", "acme\t" },
        { "tenant", "acme\u007f" },
    };

    public static TheoryData<string, string> Accepted => new()
    {
        { "t", "x" },
        { "k" + new string('a', 63), "x" },
        { "a0_.-z9", "x" },
        { "tenant", new string('v', 128) },
        { "tenant", "!~" },
        { "tenant", "acme/eu-west-1:prod" },
        { "tenant", "$acme" },
    };

    [Theory]
    [MemberData(nameof(Rejected))]
    public void APairThatBreaksARule_IsRejected(string key, string value)
    {
        Assert.Throws<ArgumentException>(() => ScopeAttributes.Empty.With(key, value));
        Assert.Throws<ArgumentException>(() => ScopeAttributes.From([new(key, value)]));
    }

    [Theory]
    [MemberData(nameof(Accepted))]
    public void APairThatKeepsEveryRule_IsAccepted(string key, string value)
    {
        var attributes = ScopeAttributes.Empty.With(key, value);

        Assert.Equal(value, attributes[key]);
    }

    [Fact]
    public void EightPairsAreAccepted_AndANinthIsRejected()
    {
        var eight = ScopeAttributes.From(Enumerable.Range(1, 8).Select(i => KeyValuePair.Create($"k{i}", $"v{i}")));

        Assert.Equal(8, eight.Count);
        Assert.Throws<ArgumentException>(() => eight.With("k9", "v9"));
        Assert.Throws<ArgumentException>(() => ScopeAttributes.From(Enumerable.Range(1, 9).Select(i => KeyValuePair.Create($"k{i}", $"v{i}"))));
    }

    [Fact]
    public void AKeyHoldsOneValue()
    {
        var attributes = ScopeAttributes.Empty.With("tenant", "acme");

        Assert.Throws<ArgumentException>(() => attributes.With("tenant", "other"));
        Assert.Throws<ArgumentException>(() => attributes.With("tenant", "acme"));
    }

    [Fact]
    public void KeysAndValuesAreOrdinalAndCaseSensitive_AndWithLeavesTheOriginalUnchanged()
    {
        var original = ScopeAttributes.Empty.With("tenant", "acme");

        var extended = original.With("tenant.region", "EU");

        Assert.Single(original);
        Assert.Equal("EU", extended["tenant.region"]);
        Assert.False(extended.ContainsKey("TENANT"));
    }

    [Fact]
    public void Extend_AddsPairs_AndKeepsEveryInheritedPair()
    {
        var parent = ScopeAttributes.Empty.With("tenant", "acme").With("region", "eu");

        var child = parent.Extend(ScopeAttributes.Empty.With("team", "blue").With("tenant", "acme"));

        Assert.Equal(ScopeAttributes.Empty.With("region", "eu").With("team", "blue").With("tenant", "acme"), child);
        Assert.Equal(2, parent.Count);
        Assert.Equal(parent, parent.Extend(ScopeAttributes.Empty));
    }

    [Fact]
    public void Extend_RejectsAChangedValue_AndACountOverTheLimit()
    {
        var parent = ScopeAttributes.Empty.With("tenant", "acme");

        var changed = Assert.Throws<ArgumentException>(() => parent.Extend(ScopeAttributes.Empty.With("tenant", "globex")));
        Assert.Contains("'tenant'", changed.Message, StringComparison.Ordinal);
        Assert.Throws<ArgumentException>(() => parent.Extend(ScopeAttributes.Empty.With("tenant", "Acme")));
        var full = ScopeAttributes.From(Enumerable.Range(1, 7).Select(i => KeyValuePair.Create($"k{i}", $"v{i}")));
        Assert.Equal(8, parent.Extend(full).Count);
        Assert.Throws<ArgumentException>(() => parent.Extend(full.With("k8", "v8")));
    }

    [Fact]
    public void Extend_NeverRemovesOrChangesAnInheritedPair()
        => Gen.Select(Pairs, Pairs).Sample((parentPairs, additionPairs) =>
        {
            var parent = ScopeAttributes.From(parentPairs);
            var additions = ScopeAttributes.From(additionPairs);
            ScopeAttributes child;
            try
            {
                child = parent.Extend(additions);
            }
            catch (ArgumentException)
            {
                Assert.True(
                    parent.Keys.Union(additions.Keys).Count() > ScopeAttributes.MaxPairs
                    || additions.Any(a => parent.TryGetValue(a.Key, out var value) && value != a.Value));
                return;
            }
            Assert.All(parent, pair => Assert.Equal(pair.Value, child[pair.Key]));
            Assert.All(additions, pair => Assert.Equal(pair.Value, child[pair.Key]));
            Assert.Equal(parent.Keys.Union(additions.Keys).Count(), child.Count);
        }, iter: 2_000);

    private static readonly Gen<KeyValuePair<string, string>[]> Pairs =
        Gen.Select(Gen.Int[0, 9], Gen.OneOfConst("a", "b")).Array[0, 6]
            .Select(pairs => pairs.DistinctBy(p => p.Item1).Select(p => KeyValuePair.Create($"k{p.Item1}", p.Item2)).ToArray());
}
