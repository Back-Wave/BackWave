namespace BackWave.Dashboard.Tests;

public sealed class LiveTextTests
{
    [Fact]
    public void WhenOnlyMarkedTextChanged_ItReturnsEveryMarkedText_InDocumentOrder_Decoded()
    {
        const string before = "<div class=\"a\"><span data-bw-text>4 s…</span><b>Check</b><span class=\"t\" data-bw-text>in 36 s</span></div>";
        const string after = "<div class=\"a\"><span data-bw-text>8 s…</span><b>Check</b><span class=\"t\" data-bw-text>in 32 s &amp; more</span></div>";

        Assert.Equal(["8 s…", "in 32 s & more"], LiveText.MarkedTextsIfOnlyTheyChanged(before, after));
    }

    [Theory]
    [InlineData("<p><span data-bw-text>4 s</span><b>Check</b></p>", "<p><span data-bw-text>8 s</span><b>Notify</b></p>")]
    [InlineData("<p><span data-bw-text>4 s</span></p>", "<p><span data-bw-text>4 s</span><span data-bw-text>1 s</span></p>")]
    [InlineData("<p><span>4 s</span></p>", "<p><span>8 s</span></p>")]
    [InlineData("<p><span data-bw-text>4 s <b>Check</b></span></p>", "<p><span data-bw-text>8 s <b>Check</b></span></p>")]
    [InlineData("<p><span title=\"a data-bw-text b\">4 s</span></p>", "<p><span title=\"a data-bw-text b\">8 s</span></p>")]
    [InlineData("<p><span data-bw-text>4 s</span></p>", "<p><span data-bw-text>two\nlines</span></p>")]
    public void AnyOtherChange_ReturnsNull_SoTheWholeRegionIsSent(string before, string after)
        => Assert.Null(LiveText.MarkedTextsIfOnlyTheyChanged(before, after));
}
