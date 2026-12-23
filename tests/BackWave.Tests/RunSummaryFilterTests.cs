using BackWave.Storage;

namespace BackWave.Tests;

public class RunSummaryFilterTests
{
    private static RunAttribute[] Attributes(int count)
        => [.. Enumerable.Range(0, count).Select(i => new RunAttribute($"key-{i}", "value"))];

    [Fact]
    public void AFilter_TakesUpToItsAttributeCap()
    {
        var filter = new RunSummaryFilter { Attributes = Attributes(RunSummaryFilter.MaxAttributes) };

        Assert.Equal(RunSummaryFilter.MaxAttributes, filter.Attributes.Count);
    }

    [Fact]
    public void AFilter_WithMoreAttributesThanItsCap_IsRejected()
    {
        var error = Assert.Throws<ArgumentException>(() => new RunSummaryFilter { Attributes = Attributes(RunSummaryFilter.MaxAttributes + 1) });

        Assert.Contains($"{RunSummaryFilter.MaxAttributes}", error.Message);
    }

    [Fact]
    public void AFilter_WithNullAttributes_IsRejected()
        => Assert.Throws<ArgumentNullException>(() => new RunSummaryFilter { Attributes = null! });

    [Fact]
    public void AFilter_WithANullAttribute_IsRejected()
    {
        var error = Assert.Throws<ArgumentException>(() => new RunSummaryFilter { Attributes = [new("region", "eu"), null!] });

        Assert.Contains("null", error.Message);
    }

    [Fact]
    public void AFilter_WhoseAgentHoldsNul_IsRejected()
    {
        var error = Assert.Throws<ArgumentException>(() => new RunSummaryFilter { Agent = "tri\0age" });

        Assert.Contains("NUL", error.Message);
    }

    [Theory]
    [InlineData("ten\0ant", "acme")]
    [InlineData("tenant", "ac\0me")]
    public void AFilter_WhoseAttributeHoldsNul_IsRejected(string key, string value)
    {
        var error = Assert.Throws<ArgumentException>(() => new RunSummaryFilter { Attributes = [new("region", "eu"), new(key, value)] });

        Assert.Contains("NUL", error.Message);
    }

    [Fact]
    public void AFilter_KeepsItsAttributes_WhenTheCallersListChangesLater()
    {
        var list = new List<RunAttribute> { new("tenant", "acme") };
        var filter = new RunSummaryFilter { Attributes = list };

        list.Add(new RunAttribute("region", "eu"));

        Assert.Equal([new RunAttribute("tenant", "acme")], filter.Attributes);
    }
}
