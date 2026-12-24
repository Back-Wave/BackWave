using BackWave.Core;
using BackWave.Storage;

namespace BackWave.Tests;

public class PurgeWalkStatusTests
{
    private static readonly DateTimeOffset Now = new(2026, 6, 1, 12, 0, 0, TimeSpan.Zero);
    private static readonly TimeSpan Day = TimeSpan.FromDays(1);

    private static PurgeWalkStatus Wrapped(DateTimeOffset? at) =>
        new() { StateClass = TerminalStateClass.SucceededOrCancelled, WrappedCutoff = at };

    [Fact]
    public void The_time_since_the_wrap_is_the_readers_cutoff_minus_the_wrap_cutoff()
    {
        Assert.Equal(TimeSpan.FromMinutes(7), Wrapped(Now - Day - TimeSpan.FromMinutes(7)).SinceWrapAt(Now, Day));
    }

    [Fact]
    public void A_reader_with_a_longer_retention_than_the_lead_reads_no_time_since_the_wrap()
    {
        Assert.Equal(TimeSpan.Zero, Wrapped(Now - TimeSpan.FromHours(1)).SinceWrapAt(Now, Day));
    }

    [Fact]
    public void A_walk_no_call_of_this_version_led_has_no_time_and_is_never_behind()
    {
        Assert.Null(Wrapped(null).SinceWrapAt(Now, Day));
        Assert.False(Wrapped(null).IsBehindAt(Now, Day));
    }

    [Fact]
    public void A_walk_is_behind_after_a_tenth_of_the_retention()
    {
        var walk = Wrapped(Now - Day - TimeSpan.FromHours(2.4));

        Assert.False(walk.IsBehindAt(Now, Day));
        Assert.True(walk.IsBehindAt(Now + TimeSpan.FromSeconds(1), Day));
    }

    [Fact]
    public void A_short_retention_counts_as_behind_only_after_a_minute()
    {
        Assert.Equal(TimeSpan.FromMinutes(1), PurgeWalkStatus.BehindThreshold(TimeSpan.FromSeconds(30)));
        Assert.Equal(TimeSpan.FromHours(2.4), PurgeWalkStatus.BehindThreshold(Day));
    }
}
