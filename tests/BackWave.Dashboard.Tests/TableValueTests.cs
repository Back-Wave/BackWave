using BackWave.Dashboard;
using BackWave.Dashboard.Components;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace BackWave.Dashboard.Tests;

internal sealed class FixedTimeProvider(DateTimeOffset now) : TimeProvider
{
    public override DateTimeOffset GetUtcNow() => now;
}

public class TableValueTests
{
    private static DateTimeOffset At(string iso) => DateTimeOffset.Parse(iso, System.Globalization.CultureInfo.InvariantCulture);

    [Theory]
    [InlineData("2026-12-26T12:53:00Z", "2026-12-26T18:00:00Z", "12:53:00Z")]
    [InlineData("2026-12-26T00:00:00Z", "2026-12-26T23:59:59Z", "00:00:00Z")]
    [InlineData("2026-12-27T02:00:00Z", "2026-12-26T12:00:00Z", "Dec 27 02:00Z")]
    [InlineData("2026-01-03T09:05:41Z", "2026-12-26T12:00:00Z", "Jan 3 09:05Z")]
    [InlineData("2025-12-27T02:00:00Z", "2026-12-26T12:00:00Z", "Dec 27 2025 02:00Z")]
    [InlineData("2027-01-01T00:30:00Z", "2026-12-31T23:59:00Z", "Jan 1 2027 00:30Z")]
    [InlineData("2026-12-31T23:50:00Z", "2027-01-01T00:10:00Z", "Dec 31 2026 23:50Z")]
    [InlineData("2026-12-26T23:30:00-05:00", "2026-12-27T06:00:00+02:00", "04:30:00Z")]
    [InlineData("2026-12-27T01:00:00+03:00", "2026-12-27T08:00:00Z", "Dec 26 22:00Z")]
    [InlineData("2026-12-26T20:00:00Z", "2026-12-27T01:00:00+09:00", "20:00:00Z")]
    public void CompactInstant_shows_only_as_much_of_the_date_as_differs_from_now(string instant, string now, string expected)
        => Assert.Equal(expected, DashboardGlossary.CompactInstant(At(instant), At(now)));

    [Theory]
    [InlineData("2026-12-26T12:53:00Z", "2026-12-26 12:53:00Z")]
    [InlineData("2026-12-26T12:53:00.5Z", "2026-12-26 12:53:00.5Z")]
    [InlineData("2026-12-26T12:53:00.1234567Z", "2026-12-26 12:53:00.1234567Z")]
    [InlineData("2026-12-26T12:53:00.1200000+02:00", "2026-12-26 10:53:00.12Z")]
    public void FullInstant_is_the_UTC_second_with_every_fraction_digit_the_value_has(string instant, string expected)
        => Assert.Equal(expected, DashboardGlossary.FullInstant(At(instant)));

    [Theory]
    [InlineData("node-a:default:0123456789abcdef0123456789abcdef", "node-a:default:01234567", "89abcdef0123456789abcdef")]
    [InlineData("ip-10-0-12-34.eu-west-1.compute.internal:billing-priority-workers:fedcba9876543210fedcba9876543210",
        "ip-10-0-12-34.eu-west-1.compute.internal:billing-priority-workers:fedcba98", "76543210fedcba9876543210")]
    [InlineData("node-a:observers:00000000000000000000000000000000", "node-a:observers:00000000", "000000000000000000000000")]
    public void SplitWorkerId_shows_the_host_group_and_first_eight_hex_digits(string id, string shown, string hidden)
    {
        Assert.Equal((shown, hidden), DashboardGlossary.SplitWorkerId(id));
        Assert.Equal(24, hidden.Length);
    }

    [Theory]
    [InlineData("worker-7")]                                              // no hex tail
    [InlineData("node-a:billing:1")]                                      // a short tail
    [InlineData("node-a:default:0123456789ABCDEF0123456789ABCDEF")]       // uppercase hex
    [InlineData("node-a:default-0123456789abcdef0123456789abcdef")]       // no colon before the hex
    [InlineData("0123456789abcdef0123456789abcdef")]                      // the hex alone
    [InlineData("")]
    public void SplitWorkerId_shows_an_id_of_another_shape_whole(string id)
        => Assert.Equal((id, ""), DashboardGlossary.SplitWorkerId(id));

    [Fact]
    public async Task TimeValue_without_an_instant_renders_the_empty_cell_mark_and_no_time_element()
    {
        var html = await RenderTimeAsync(null);
        // The renderer encodes the mark as a character reference, as it does in every other empty cell.
        Assert.Equal("&#x2014;", html.Trim());
        Assert.DoesNotContain("<time", html);
    }

    [Fact]
    public async Task TimeValue_shows_the_short_form_and_carries_the_full_value()
    {
        var html = await RenderTimeAsync(At("2026-12-25T07:15:09+01:00"));
        Assert.Equal(
            "<time class=\"bw-time\" datetime=\"2026-12-25T06:15:09Z\" title=\"2026-12-25 06:15:09Z\" aria-label=\"2026-12-25 06:15:09Z\">Dec 25 06:15Z</time>",
            html.Trim());
    }

    [Fact]
    public async Task TimeValue_with_fractions_keeps_all_of_them_in_its_title_and_accessible_name()
    {
        var html = await RenderTimeAsync(At("2026-12-26T09:41:07.1234567Z"));
        Assert.Equal(
            "<time class=\"bw-time\" datetime=\"2026-12-26T09:41:07.123Z\" title=\"2026-12-26 09:41:07.1234567Z\" aria-label=\"2026-12-26 09:41:07.1234567Z\">09:41:07Z</time>",
            html.Trim());
    }

    private static Task<string> RenderTimeAsync(DateTimeOffset? at)
    {
        var services = new ServiceCollection()
            .AddLogging()
            .AddSingleton<TimeProvider>(new FixedTimeProvider(At("2026-12-26T12:00:00Z")))
            .BuildServiceProvider();
        var context = new DefaultHttpContext { RequestServices = services };
        return DashboardRenderer.RenderAsync(context, typeof(TimeValue),
            new Dictionary<string, object?> { [nameof(TimeValue.At)] = at }, document: false);
    }
}
