using BackWave.Storage;

namespace BackWave.Tests;

public class PurgeWalkTests
{
    private static readonly DateTimeOffset T0 = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
    private static readonly PurgeWindow At = new(T0, 7);
    private static readonly PurgeWindow Later = new(T0.AddHours(1), 9);

    [Fact]
    public void Only_a_call_with_the_latest_cutoff_starts_the_walk_over()
    {
        var walk = new PurgeWalk(At, T0.AddDays(1), 0, T0);

        var earlier = walk.Next(T0.AddHours(-6), movingEnd: null, batchFilled: false);
        Assert.Equal(At, earlier.From);
        Assert.Equal(T0.AddDays(1), earlier.LatestCutoff);

        var latest = earlier.Next(T0.AddDays(2), movingEnd: null, batchFilled: false);
        Assert.Equal(new PurgeWalk(PurgeWindow.Start, T0.AddDays(2), 0, T0.AddDays(2)), latest);
    }

    [Fact]
    public void A_call_with_an_earlier_cutoff_moves_the_walk_up_to_its_own_cutoff()
    {
        var walk = new PurgeWalk(At, T0.AddDays(1), 3, T0);

        Assert.Equal(new PurgeWalk(Later, T0.AddDays(1), 0, T0), walk.Next(T0.AddHours(2), Later, batchFilled: false));
    }

    [Fact]
    public void A_call_that_fills_its_batch_keeps_the_walk_where_it_was()
    {
        var walk = new PurgeWalk(At, T0, 0, T0);

        Assert.Equal(At, walk.Next(T0.AddDays(1), Later, batchFilled: true).From);
        Assert.Equal(At, walk.Next(T0.AddDays(1), movingEnd: null, batchFilled: true).From);
    }

    [Fact]
    public void A_call_with_an_earlier_cutoff_takes_the_lead_once_the_walk_has_stalled_long_enough()
    {
        var walk = new PurgeWalk(At, T0.AddDays(30), 0, T0.AddDays(30));
        for (var call = 0; call < PurgeWalk.StalledCallsBeforeTakeover; call++)
        {
            Assert.False(walk.Leads(T0));
            walk = walk.Next(T0, movingEnd: null, batchFilled: false);
            Assert.Equal(At, walk.From);
        }

        Assert.True(walk.Leads(T0));
        Assert.Equal(new PurgeWalk(PurgeWindow.Start, T0, 0, T0), walk.Next(T0, movingEnd: null, batchFilled: false));
    }

    [Fact]
    public void A_lead_call_that_reaches_the_end_without_filling_its_batch_records_its_cutoff_as_the_wrap()
    {
        var walk = new PurgeWalk(At, T0, 0, T0.AddHours(-5));

        Assert.Equal(T0.AddHours(1), walk.Next(T0.AddHours(1), movingEnd: null, batchFilled: false).WrappedCutoff);
    }

    [Fact]
    public void A_small_class_records_a_wrap_on_every_call()
    {
        var walk = PurgeWalk.Initial;
        for (var call = 1; call <= 3; call++)
        {
            walk = walk.Next(T0.AddMinutes(call), movingEnd: null, batchFilled: false);
            Assert.Equal(T0.AddMinutes(call), walk.WrappedCutoff);
        }
    }

    [Fact]
    public void A_call_that_does_not_wrap_keeps_the_last_wrap()
    {
        var walk = new PurgeWalk(At, T0, 0, T0.AddHours(-5));

        Assert.Equal(T0.AddHours(-5), walk.Next(T0.AddHours(1), Later, batchFilled: false).WrappedCutoff);
        Assert.Equal(T0.AddHours(-5), walk.Next(T0.AddHours(1), movingEnd: null, batchFilled: true).WrappedCutoff);
        Assert.Equal(T0.AddHours(-5), walk.Next(T0.AddHours(-1), movingEnd: null, batchFilled: false).WrappedCutoff);
    }

    [Fact]
    public void The_first_lead_call_starts_the_count_when_no_wrap_is_recorded()
    {
        Assert.Equal(T0, PurgeWalk.Initial.Next(T0, Later, batchFilled: false).WrappedCutoff);

        var olderNodeRow = new PurgeWalk(At, T0, 0, WrappedCutoff: null);
        Assert.Equal(T0.AddHours(1), olderNodeRow.Next(T0.AddHours(1), movingEnd: null, batchFilled: true).WrappedCutoff);
        Assert.Null(olderNodeRow.Next(T0.AddHours(-1), Later, batchFilled: false).WrappedCutoff);
    }
}
