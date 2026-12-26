using BackWave.Pro.Agents;
using BackWave.Storage;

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

    private static readonly AgentViewReach Everything = new(ScopeAttributes.Empty);
    private static readonly AgentViewReach OnlyAcme = new(ScopeAttributes.From([new("tenant", "acme")]));

    private static AgentRunSummary HeldRun(Guid runId, AgentBudgetScope? scope) => new()
    {
        RunId = runId,
        Agent = "refunder",
        Version = 1,
        Status = AgentRunStatus.Waiting,
        Wait = new AgentRunWait(AgentWaitReason.BudgetExhausted, Now.AddMinutes(-1)),
        NodeExecutions = 1,
        StartedAt = Now.AddMinutes(-2),
        RefreshedAt = Now,
        BudgetHold = scope is { } s ? new BudgetHold("payments.refund", s, "cents", 4_000) : null,
    };

    private static BudgetRow RowOf(AgentBudgetScope scope, long consumed) => new()
    {
        BudgetKey = BudgetRules.Key(scope.Key, scope.Value!, "cents"), Mode = BudgetMode.Hard, Unit = "cents", Limit = 10_000, Consumed = consumed, Reserved = 0,
    };

    [Fact]
    public void AHeldRowWhoseHoldTheListHasNotRead_ReadsNoBudget_AndSaysSo()
    {
        var run = HeldRun(Guid.NewGuid(), scope: null);

        Assert.Null(AgentRunsRows.HoldKey(run, Everything));
        Assert.Equal(new RunSpend.HeldByUnnamedBudget(AgentRunsRows.HoldNotReadYet), AgentRunsRows.Held(run, Everything, row: null));
    }

    [Fact]
    public void AHeldRowWhoseBudgetCountsRunsOutsideTheView_ReadsNoBudget_AndSaysItsAmountsAreHidden()
    {
        var run = HeldRun(Guid.NewGuid(), AgentBudgetScope.Global);

        Assert.Null(AgentRunsRows.HoldKey(run, OnlyAcme));
        Assert.Equal(
            new RunSpend.HeldByUnnamedBudget("The budget global (cents) holds this run. It also counts runs outside your view, so its amounts are hidden."),
            AgentRunsRows.Held(run, OnlyAcme, RowOf(AgentBudgetScope.Global, 9_000)));
    }

    [Fact]
    public void AHeldRowWhoseBudgetTheViewReaches_ReadsThatBudget()
    {
        var runId = Guid.NewGuid();
        Assert.Equal($"$all=*/cents", AgentRunsRows.HoldKey(HeldRun(runId, AgentBudgetScope.Global), Everything));
        Assert.Equal("tenant=acme/cents", AgentRunsRows.HoldKey(HeldRun(runId, AgentBudgetScope.Attribute("tenant", "acme")), OnlyAcme));
        Assert.Equal($"$run={runId:D}/cents", AgentRunsRows.HoldKey(HeldRun(runId, AgentBudgetScope.Run(runId)), OnlyAcme));
    }

    [Fact]
    public void AHeldRowWhoseBudgetHasNoRow_SaysNoSpendCreatedIt()
        => Assert.Equal(
            new RunSpend.HeldByUnnamedBudget("The budget tenant=acme (cents) holds this run. No spend has created it yet, so it has no meter."),
            AgentRunsRows.Held(HeldRun(Guid.NewGuid(), AgentBudgetScope.Attribute("tenant", "acme")), OnlyAcme, row: null));

    [Fact]
    public void AHeldRowWhoseBudgetHasARow_DrawsItsMeterInRed_WithWhatTheEffectNeeds_AndTitlesItWithWhatIsLeft()
    {
        var held = Assert.IsType<RunSpend.Held>(AgentRunsRows.Held(HeldRun(Guid.NewGuid(), AgentBudgetScope.Global), Everything, RowOf(AgentBudgetScope.Global, 9_000)));

        Assert.Equal(("global", MeterTone.Red, "payments.refund needs up to 4,000", 90.0), (held.Meter.Label, held.Meter.Tone, held.Meter.Holds, held.Meter.FillPercent));
        Assert.Equal("Budget exhausted: the global cents budget has 1,000 left; payments.refund needs up to 4,000", held.Title);
    }
}
