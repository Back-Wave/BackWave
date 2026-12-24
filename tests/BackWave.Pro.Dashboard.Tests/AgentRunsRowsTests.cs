using BackWave.Pro.Agents;

namespace BackWave.Pro.Dashboard.Tests;

public sealed class AgentRunsRowsTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 1, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void PastTheGroupedCountsReadCap_TheCardsAnOperatorActsOn_ShowTheExactCounts_NotZeroPlus()
    {
        var cut = Counts(new AgentRunCount(0, AtLeast: true), all: new AgentRunCount(AgentMonitor.MaxCount, AtLeast: true));
        Assert.True(AgentRunsCounts.IsCut(cut));

        var exact = AgentRunsCounts.WithExact(
            cut,
            attention: new AgentRunCount(9, false),
            failed: new AgentRunCount(3, false),
            waits: AgentRunsCounts.ActedOn.ToDictionary(r => r, r => new AgentRunCount(r == AgentWaitReason.Approval ? 2 : 1, false)));
        var cards = StatCards.Of(exact).ToDictionary(c => c.Label);

        Assert.Equal("2", cards["needs a person"].Value);
        Assert.Equal("3", cards["held"].Value);
        Assert.Equal(("3", true), (cards["failed"].Value, cards["failed"].Red));
        Assert.Equal("9", AgentRunsTabs.Of(AgentRunsTab.Attention).Count(exact).Count.ToString(System.Globalization.CultureInfo.InvariantCulture));
        Assert.Equal("0+ · 0+", cards["running · waiting"].Value);
    }

    [Fact]
    public void TheRunsThatNeedAPerson_AreExactlyTheFailedRuns_AndTheWaitingRunsOfTheActedOnReasons()
    {
        foreach (var status in Enum.GetValues<AgentRunStatus>())
        {
            foreach (var reason in Enum.GetValues<AgentWaitReason>().Select(r => (AgentWaitReason?)r).Append(null))
            {
                Assert.Equal(
                    status == AgentRunStatus.Failed || (status == AgentRunStatus.Waiting && reason is { } r && AgentRunsCounts.ActedOn.Contains(r)),
                    AgentRunSummaries.NeedsAttention(status, reason));
            }
        }
    }

    [Fact]
    public void AGroupedCountBelowItsReadCap_IsNotCut_EvenWhenAllPassesTheCountLimit()
        => Assert.False(AgentRunsCounts.IsCut(Counts(new AgentRunCount(40, false), all: new AgentRunCount(AgentMonitor.MaxCount, AtLeast: true))));

    private static AgentRunCounts Counts(AgentRunCount each, AgentRunCount all) => new(
        all,
        each,
        Enum.GetValues<AgentRunStatus>().ToDictionary(s => s, _ => each),
        Enum.GetValues<AgentWaitReason>().ToDictionary(r => r, _ => each));

    [Theory]
    [InlineData(AgentRunStatus.Waiting, AgentWaitReason.Paused, "amber")]
    [InlineData(AgentRunStatus.Waiting, AgentWaitReason.Approval, "amber")]
    [InlineData(AgentRunStatus.Waiting, AgentWaitReason.Quarantined, "red")]
    [InlineData(AgentRunStatus.Waiting, AgentWaitReason.BudgetExhausted, "red")]
    [InlineData(AgentRunStatus.Waiting, AgentWaitReason.Signal, "amber")]
    [InlineData(AgentRunStatus.Waiting, AgentWaitReason.Delay, "amber")]
    [InlineData(AgentRunStatus.Failed, null, "red")]
    [InlineData(AgentRunStatus.Running, null, "wave")]
    [InlineData(AgentRunStatus.Completed, null, "green")]
    [InlineData(AgentRunStatus.Cancelled, null, "grey")]
    [InlineData(AgentRunStatus.Drained, null, "grey")]
    public void TheChainGlyphsLastCell_TakesTheToneOfTheRunsState_AndAgreesWithTheReasonLabel(
        AgentRunStatus status, AgentWaitReason? reason, string tone)
    {
        var run = new AgentRunSummary
        {
            RunId = Guid.NewGuid(),
            Agent = "brief",
            Version = 1,
            Status = status,
            Wait = reason is { } r ? new AgentRunWait(r, Now.AddMinutes(-3)) : null,
            NodeExecutions = 4,
            StartedAt = Now.AddMinutes(-5),
            RefreshedAt = Now,
        };

        var row = AgentRunsRows.Row(run, RunSpend.None, Now);

        Assert.Equal(tone, row.Glyph.Tone);
        if (row.Why is { } why)
        {
            Assert.Equal(why.Tone, row.Glyph.Tone);
        }
    }
}
