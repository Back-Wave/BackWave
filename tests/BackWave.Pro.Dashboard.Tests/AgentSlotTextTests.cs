using BackWave.Pro.Agents;

namespace BackWave.Pro.Dashboard.Tests;

public sealed class AgentSlotTextTests
{
    [Fact]
    public void EachDecision_ReadsAsTheStepsListShowsIt_WithTheNamesStrong()
    {
        var research = Fixtures.Research();
        var survey = Fixtures.Survey();

        Assert.Equal(
            [
                "FanOut → **Search** ×3 (eu-oj, news, arxiv), join at **Evaluate**",
                "pass-through slot appended 3 branches and the join",
                "branch Completed",
                "branch Failed: arxiv rate-limited after 3 attempts",
                "Continue → **Draft**",
                "Effect **publish-article**, then → **Publish**",
                "governed step dispatched, then → **Publish**",
                "Complete: ended the run",
            ],
            new[] { research.Slots[0], research.Slots[1], research.Slots[2], research.Slots[9], research.Slots[10], research.Slots[11], research.Slots[13], research.Slots[14] }
                .Select(s => Text(s)));
        Assert.Equal("FanOut → **Search, Explode** ×3 (web, docs, broken), join at **Merge**", Text(survey.Slots[0]));
        Assert.Equal("no decision committed: its job failed", Text(Fixtures.Failed().Slots[1]));
        Assert.Equal("Suspend for signal **approve-scope**, no timeout", Text(Fixtures.Quarantined().Slot(s => s.Decision is AgentSlotDecision.Suspend)));
        Assert.Equal("StartChild **kyc-check**, then → **RunKyc**", Text(Fixtures.Child().Slots[0]));
        Assert.Equal("paused by a disable before its work started", Text(Fixtures.Paused().Slots[1]));
        Assert.Equal("queued", Text(Fixtures.Refund().Slots[^1]));
    }

    [Fact]
    public void ACommittedTimeoutOrDelay_ReadsAsTheDurationTheNodeAskedFor()
    {
        var suspended = Fixtures.Quarantined().Slot(s => s.Decision is AgentSlotDecision.Suspend);
        var deadline = suspended.EndedAt!.Value.AddHours(24).AddMilliseconds(-700);
        var withTimeout = suspended with { Decision = new AgentSlotDecision.Suspend("approve-scope", deadline) };
        var refund = Fixtures.Refund();

        Assert.Equal("Suspend for signal **approve-scope**, timeout 24h", Text(withTimeout));
        Assert.Equal("Delay → **Check** after 1h", Text(Fixtures.DelayLoop(checks: 2).Slot(s => s.Decision is AgentSlotDecision.Delay)));
        Assert.Equal(
            "asked for an approval of **issue-refund**, expires after 2d",
            Text(refund.Slot(s => s.Decision is AgentSlotDecision.AwaitApproval)));
        Assert.Equal(
            "Suspend for signal **approve-scope**, timeout at 2026-12-24 18:03Z",
            Text(withTimeout with
            {
                Status = AgentSlotStatus.Running,
                EndedAt = null,
                Decision = new AgentSlotDecision.Suspend("approve-scope", new DateTimeOffset(2026, 12, 24, 18, 3, 45, TimeSpan.Zero)),
            }));
    }

    [Theory]
    [InlineData(30 * 60 - 0.9, "30m")]
    [InlineData(42, "42 s")]
    [InlineData(90 - 0.3, "1m 30s")]
    [InlineData(10 * 60 + 47.4, "10m 47s")]
    [InlineData(2 * 3600 - 2.2, "2h")]
    [InlineData(24 * 3600 - 0.6, "24h")]
    public void ADurationTheNodeAskedFor_RoundsToTheSecond_AndToAMinuteOrHourOnlyWithinAFewSeconds(double seconds, string after)
    {
        var delayed = Fixtures.DelayLoop(checks: 2).Slot(s => s.Decision is AgentSlotDecision.Delay);
        var asked = delayed with { Decision = new AgentSlotDecision.Delay(delayed.EndedAt!.Value.AddSeconds(seconds), "Check") };

        Assert.Equal($"Delay → **Check** after {after}", Text(asked));
    }

    [Fact]
    public void TheSpanANodeAskedFor_ReadsTheSame_InItsDecision_AndInTheWaitOrDelayThatFollows()
    {
        var refund = Fixtures.Refund();
        var ask = refund.Slots[^2];
        var request = (AgentSlotDecision.AwaitApproval)ask.Decision!;
        var expiring = ask with { Decision = request with { Deadline = ask.EndedAt!.Value.AddHours(24).AddMilliseconds(-600) } };
        var wait = AgentSteps.Build([.. refund.Slots.SkipLast(2), expiring, refund.Slots[^1]], false, null).OfType<StepEntry.ApprovalWait>().Single();

        var chain = new SlotChain();
        var delaying = chain.Node("Check", new AgentSlotDecision.Delay(Fixtures.T0, "Check"));
        var until = delaying.EndedAt!.Value.AddSeconds(90).AddMilliseconds(-300);
        chain.Pause(TimeSpan.FromSeconds(1));
        chain.Pass(new AgentSlotDecision.Release(until, "Check"));
        chain.Node("Check", null, AgentSlotStatus.Queued, due: until);
        var delay = AgentSteps.Build(chain.Slots, false, null).OfType<StepEntry.DelayNote>().Single();

        Assert.Equal(
            ("asked for an approval of **issue-refund**, expires after 24h", "waited 24h for approval · expired"),
            (Text(expiring), AgentSlotText.ApprovalLine(wait, refund.Now.AddDays(3))));
        Assert.Equal(
            ("Delay → **Check** after 1m 30s", "delay 1m 30s requested"),
            (Text(delaying with { Decision = new AgentSlotDecision.Delay(until, "Check") }), AgentSlotText.DelayLine(delay, until.AddHours(1))));
    }

    [Theory]
    [InlineData(1_000, "1 s")]
    [InlineData(1_500, "1.5 s")]
    [InlineData(250, "250 ms")]
    [InlineData(40_000, "40 s")]
    [InlineData(90_000, "1m 30s")]
    [InlineData(90_500, "1m 30.5s")]
    [InlineData(3_645_000, "1h 45s")]
    [InlineData(174_600_000, "2d 30m")]
    [InlineData(119_999, "1m 59.999s")]
    public void ADelayTheNodeGaveAsADuration_ReadsTheDurationItGave_NotTheTimeLeftAfterItsSlotCommitted(int ms, string asked)
    {
        var chain = new SlotChain();
        var given = TimeSpan.FromMilliseconds(ms);
        var returned = chain.Clock.AddMilliseconds(40);
        var delaying = chain.Node("Check", new AgentSlotDecision.Delay(returned + given, "Check") { For = given });
        Assert.True(returned + given - delaying.EndedAt!.Value < given);
        chain.Pass(new AgentSlotDecision.Release(returned + given, "Check"));
        chain.Node("Check", null, AgentSlotStatus.Queued, due: returned + given);
        var delay = AgentSteps.Build(chain.Slots, false, null).OfType<StepEntry.DelayNote>().Single();

        Assert.Equal(
            ($"Delay → **Check** after {asked}", $"delay {asked} requested"),
            (Text(delaying), AgentSlotText.DelayLine(delay, returned.AddDays(3))));
    }

    [Fact]
    public void ADeadlineAtTheEndOfTime_IsNoDeadline_AndOneThatPassed_ReadsExpired()
    {
        var quarantined = Fixtures.Quarantined();
        var refund = Fixtures.Refund();
        var suspended = quarantined.Slot(s => s.Decision is AgentSlotDecision.Suspend);
        var forever = refund.Run with { Wait = refund.Run.Wait! with { Until = DateTimeOffset.MaxValue } };
        var signal = quarantined.Run with { Wait = new AgentWait(AgentWaitReason.Signal, null, "approve-scope") { ExecutionId = quarantined.Slots[^1].ExecutionId } };
        var timedOut = quarantined.Slots[^1] with { DueAt = quarantined.Now.AddMinutes(-1) };

        Assert.Equal(
            "Suspend for signal **approve-scope**, no timeout",
            Text(suspended with { Decision = new AgentSlotDecision.Suspend("approve-scope", DateTimeOffset.MaxValue) }));
        Assert.Equal("waits for approval", Text(refund.Slots[^1], AgentSteps.WaitOf(forever, refund.Slots), refund.Now));
        Assert.Equal("approval for issue-refund", AgentRunText.WaitLine(forever, null, null, refund.Now));
        Assert.Equal("waits for approval, expired", Text(refund.Slots[^1], AgentSteps.WaitOf(refund.Run, refund.Slots), refund.Now.AddDays(3)));
        Assert.Equal("approval for issue-refund · expired", AgentRunText.WaitLine(refund.Run, null, null, refund.Now.AddDays(3)));
        Assert.Equal(
            "waits for signal **approve-scope**, timed out",
            Text(timedOut, AgentSteps.WaitOf(signal, [.. quarantined.Slots.SkipLast(1), timedOut]), quarantined.Now));
    }

    [Fact]
    public void ARetryingSlot_ReadsRetrying_AndASlotARunEndedAtItsStart_ReadsHowItEnded()
    {
        var research = Fixtures.Research();
        var retrying = research.Slots[14] with { Status = AgentSlotStatus.Retrying, EndedAt = null, Decision = null };
        var drained = research.Slots[14] with { Decision = new AgentSlotDecision.End(AgentRunStatus.Drained, ["Drain run"]) };
        var limit = research.Slots[14] with { Decision = new AgentSlotDecision.End(AgentRunStatus.Failed, ["MaxDuration"]) };

        Assert.Equal(("retrying", "1 s…"), (Text(retrying), AgentSlotText.Took(retrying, research.Run, research.Now)));
        Assert.Equal(("navy", "Ended the run Drained"), (AgentRunMarkup.Look(drained).Tone, AgentRunMarkup.Look(drained).Label));
        Assert.Equal("red", AgentRunMarkup.Look(limit).Tone);
        Assert.Equal(("red", "Failed"), (AgentRunMarkup.Look(Fixtures.Failed().Slots[1]).Tone, AgentRunMarkup.Look(Fixtures.Failed().Slots[1]).Label));
    }

    [Fact]
    public void TheSlotARunWaitsAt_SaysWhatTheRunWaitsFor_NotQueued()
    {
        var quarantined = Fixtures.Quarantined();
        var refund = Fixtures.Refund();
        var child = Fixtures.Child();
        var delay = Fixtures.DelayLoop();
        var paused = Fixtures.Paused();
        var withTimeout = quarantined.Slots[^1] with { DueAt = quarantined.Now.AddHours(24) };

        Assert.Equal("waits for signal **approve-scope**, no timeout", Waiting(quarantined, quarantined.Slots[^1]));
        Assert.Equal("waits for signal **approve-scope**, timeout in 24h", Waiting(quarantined with { Slots = [.. quarantined.Slots.SkipLast(1), withTimeout] }, withTimeout));
        Assert.Equal("waits for approval, expires in 47h 13m", Waiting(refund, refund.Slots[^1]));
        Assert.Equal("waits for child run **91d4c7e8**", Waiting(child, child.Slots[^1]));
        Assert.Equal("delayed, runs in 48m", Waiting(delay, delay.Slots[^1]));
        Assert.Equal("paused by a disable: runs once it is lifted", Waiting(paused, paused.Slots[^1]));
        Assert.Equal(
            "held by a quarantine: runs once it is released",
            Waiting(paused with { Run = paused.Run with { Wait = new AgentWait(AgentWaitReason.Quarantined, null) } }, paused.Slots[^1]));
        Assert.Equal(
            "waits for a budget: too little is left for the effect",
            Waiting(paused with { Run = paused.Run with { Wait = new AgentWait(AgentWaitReason.BudgetExhausted, null) } }, paused.Slots[^1]));
    }

    [Fact]
    public void AQueuedSlotNoWaitNames_StillReadsQueued()
    {
        var quarantined = Fixtures.Quarantined();
        var running = quarantined with { Run = quarantined.Run with { Status = AgentRunStatus.Running, Wait = null } };
        var other = quarantined.Slots[^1] with { ExecutionId = Guid.NewGuid() };

        Assert.Equal("queued", Waiting(running, running.Slots[^1]));
        Assert.Equal("queued", Text(other, AgentSteps.WaitOf(quarantined.Run, quarantined.Slots)));
        Assert.Equal("Suspend for signal **approve-scope**, no timeout", Waiting(quarantined, quarantined.Slot(s => s.Decision is AgentSlotDecision.Suspend)));
    }

    [Fact]
    public void AStep_TookFromItsStartToItsEnd_AndAGovernedStepFromWhenItWasQueued()
    {
        var research = Fixtures.Research();
        var refund = Fixtures.Refund();
        var running = research.Slots[14] with { Status = AgentSlotStatus.Running, EndedAt = null };

        Assert.Equal("19 s", AgentSlotText.Took(research.Slots[11], research.Run, research.Now));
        Assert.Equal("250 ms", AgentSlotText.Took(research.Slots[13], research.Run, research.Now));
        Assert.Equal("1 s…", AgentSlotText.Took(running, research.Run, research.Now));
        Assert.Equal("running…", AgentSlotText.Took(running with { StartedAt = null, QueuedAt = null }, research.Run, research.Now));
        Assert.Equal("47m…", AgentSlotText.Took(refund.Slots[^1], refund.Run, refund.Now));
        Assert.Equal("-", AgentSlotText.Took(research.Slots[11] with { StartedAt = null, QueuedAt = null }, research.Run, research.Now));
    }

    [Fact]
    public void AnOpenStep_OfAnEndedRun_TookExactlyUntilTheRunEnded()
    {
        var refund = Fixtures.Refund();
        var open = refund.Slots[^1];
        var ended = refund.Run with { EndedAt = open.QueuedAt!.Value.AddSeconds(187) };

        Assert.Equal("3m 7s", AgentSlotText.Took(open, ended, ended.EndedAt!.Value.AddHours(5)));
    }

    [Fact]
    public void AControlsScope_ReadsAsAnAttributePair_OrALevelAndItsValue()
    {
        var run = Guid.Parse("8e15c9a3-7d04-4b62-9f1e-a3c58d0b2e79");

        Assert.Equal("tenant=globex", AgentSlotText.Scope(AgentControlScope.Attribute("tenant", "globex")));
        Assert.Equal("run 8e15c9a3", AgentSlotText.Scope(AgentControlScope.Run(run)));
        Assert.Equal("definition research", AgentSlotText.Scope(AgentControlScope.Definition("research")));
    }

    [Fact]
    public void AChildRunRow_NamesTheChildsAgent_OrItsIdWhenTheAgentIsNotKnown()
    {
        var child = AgentSteps.Build(Fixtures.Child().Slots, false, null).OfType<StepEntry.ChildRun>().First();

        Assert.Equal("child run kyc-check", AgentSlotText.ChildLine(child));
        Assert.Equal("child run b3f0a6c2", AgentSlotText.ChildLine(child with { Agent = null }));
    }

    private static string Text(AgentSlotView slot, SlotWait? waiting = null, DateTimeOffset? now = null)
        => string.Concat(AgentSlotText.Decision(slot, waiting, now ?? Fixtures.T0).Select(r => r.Strong ? $"**{r.Text}**" : r.Text));

    private static string Waiting(Scenario scenario, AgentSlotView slot) => Text(slot, AgentSteps.WaitOf(scenario.Run, scenario.Slots), scenario.Now);
}
