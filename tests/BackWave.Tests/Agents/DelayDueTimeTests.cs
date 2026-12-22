using BackWave.Pro.Agents;

namespace BackWave.Tests.Agents;

/// <summary>
/// A delay ends at an instant every store keeps, so the slot a store holds due at the end of a delay runs its node, and
/// a slot that a wake reaches early releases the delay to a due time after the instant it ran at.
/// </summary>
public sealed class DelayDueTimeTests
{
    private static readonly DateTimeOffset T0 = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    private static readonly byte[] RunKey = new byte[32];

    public static TheoryData<DateTimeOffset> Ends() =>
    [
        .. Enumerable.Range(0, 10).Select(ticks => T0.AddTicks(ticks)),
        new DateTimeOffset(2026, 1, 1, 2, 0, 0, TimeSpan.FromHours(2)).AddTicks(3),
        DateTimeOffset.MaxValue,
    ];

    [Theory]
    [MemberData(nameof(Ends))]
    public void ADelay_EndsNoEarlierThanItsNodeAsked_AtAnInstantEveryStoreKeeps(DateTimeOffset until)
    {
        var end = DelayEnd(until);

        Assert.Equal(end, Kept(end));
        Assert.True(end >= until || until == DateTimeOffset.MaxValue);
        Assert.True((end - until).Duration() < TimeSpan.FromMicroseconds(1));
    }

    [Theory]
    [MemberData(nameof(Ends))]
    public void ASlotDueAtTheEndOfItsDelay_RunsItsNode_OnAClockStoppedAtTheDueTimeTheStoreKept(DateTimeOffset until)
    {
        var node = new SlotWork.RunNode("wake", StateAddress.Of(RunKey, [2]), Due: DelayEnd(until));

        Assert.Same(node, AgentRuns.At(node, Kept(node.Due!.Value)));
    }

    [Theory]
    [MemberData(nameof(Ends))]
    public void ASlotAtAnyInstant_RunsItsNode_OrReleasesTheDelayToADueTimeTheStoreKeepsAfterThatInstant(DateTimeOffset until)
    {
        var node = new SlotWork.RunNode("wake", StateAddress.Of(RunKey, [2]), Due: DelayEnd(until));
        var end = node.Due!.Value;

        for (var now = end.AddTicks(-2 * TimeSpan.TicksPerMicrosecond); now < end; now = now.AddTicks(1))
        {
            var release = Assert.IsType<SlotWork.Release>(AgentRuns.At(node, now));
            Assert.True(Kept(release.Until) > now, $"At {now:O} the successor is due at {Kept(release.Until):O}, so the pump claims it again at once.");
        }
        Assert.Same(node, AgentRuns.At(node, end));
    }

    private static DateTimeOffset DelayEnd(DateTimeOffset until)
        => Assert.IsType<SlotOutput.Delayed>(AgentRuns.Output("sleep", StateAddress.Of(RunKey, [1]), new NodeStep.Delay(until, "wake", [2], RouteCursor.Empty), RunKey)).Until;

    /// <summary>The due time the coarsest store keeps for <paramref name="due"/>: Postgres keeps whole microseconds and drops the rest.</summary>
    private static DateTimeOffset Kept(DateTimeOffset due) => due.AddTicks(-(due.UtcTicks % TimeSpan.TicksPerMicrosecond));
}
