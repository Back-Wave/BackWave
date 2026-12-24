using BackWave.Storage;

namespace BackWave.Tests;

public class PurgeWindowsTests
{
    private static readonly DateTimeOffset T0 = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
    private const TerminalStateClass Dead = TerminalStateClass.DeadLetteredOrQuarantined;

    [Fact]
    public void A_call_that_overlaps_another_does_not_move_the_window_back()
    {
        var windows = new PurgeWindows();
        var shared = new PurgeWindow(T0, 7);
        windows.Move(Dead, T0.AddDays(1), PurgeWindow.Start, shared, batchFilled: false);

        // Two calls read the same position; the later cutoff's moves on, the earlier cutoff's finds nothing.
        var readByLater = windows.From(Dead);
        var readByEarlier = windows.From(Dead);
        windows.Move(Dead, T0.AddDays(1), readByLater, new PurgeWindow(T0.AddHours(1), 9), batchFilled: false);
        windows.Move(Dead, T0.AddHours(-6), readByEarlier, movingEnd: null, batchFilled: false);

        Assert.Equal(new PurgeWindow(T0.AddHours(1), 9), windows.From(Dead));
    }

    [Fact]
    public void Only_a_call_with_the_latest_cutoff_starts_the_window_over()
    {
        var windows = new PurgeWindows();
        var at = new PurgeWindow(T0, 7);
        windows.Move(Dead, T0.AddDays(1), PurgeWindow.Start, at, batchFilled: false);

        windows.Move(Dead, T0.AddHours(-6), windows.From(Dead), movingEnd: null, batchFilled: false);
        Assert.Equal(at, windows.From(Dead));

        windows.Move(Dead, T0.AddDays(1), windows.From(Dead), movingEnd: null, batchFilled: false);
        Assert.Equal(PurgeWindow.Start, windows.From(Dead));
    }

    [Fact]
    public void A_call_that_fills_its_batch_keeps_the_window_where_it_was()
    {
        var windows = new PurgeWindows();
        var at = new PurgeWindow(T0, 7);
        windows.Move(TerminalStateClass.SucceededOrCancelled, T0.AddDays(1), PurgeWindow.Start, at, batchFilled: false);

        windows.Move(TerminalStateClass.SucceededOrCancelled, T0.AddDays(1), at, new PurgeWindow(T0.AddHours(1), 9), batchFilled: true);

        Assert.Equal(at, windows.From(TerminalStateClass.SucceededOrCancelled));
        Assert.Equal(PurgeWindow.Start, windows.From(Dead));
    }
}
