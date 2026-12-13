using BackWave.Pro.Agents;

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
        Assert.NotEqual("eu", extended["tenant.region"]);
        Assert.False(extended.ContainsKey("TENANT"));
    }
}
