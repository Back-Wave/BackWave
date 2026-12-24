using BackWave.Pro.Agents;
using BackWave.Storage;

namespace BackWave.Pro.Dashboard.Tests;

public sealed class AgentStepsTests
{
    [Fact]
    public void TheResearchLoop_NumbersItsSteps_AndPutsEachFanOutsBranchesInLanes()
    {
        var entries = AgentSteps.Build(Fixtures.Research().Slots, showSystem: false, limit: null);

        Assert.Equal(
            ["1 Plan", "fan-out: eu-oj 2, news 3, arxiv 4 → Evaluate", "5 Evaluate", "fan-out: eu-oj 6, news 7, arxiv 8 → Evaluate", "9 Evaluate", "10 Draft",
                "approval publish-article", "11 publish-article", "12 Publish"],
            entries.Select(Describe));
    }

    [Fact]
    public void AFanOut_ReportsItsWallTime_FromItsLanes()
    {
        var fanOut = AgentSteps.Build(Fixtures.Research().Slots, false, null).OfType<StepEntry.FanOut>().First();

        Assert.Equal(["Search", "Search", "Search"], fanOut.Lanes.Select(l => l.Node));
        Assert.Equal(TimeSpan.FromSeconds(7.9), fanOut.End - fanOut.Start);
        Assert.Equal("7.9 s", AgentSlotText.Wall(fanOut, Fixtures.T0.AddDays(1)));
    }

    [Fact]
    public void AFanOutWithALaneThatStillRuns_HasNoEnd_AndItsWallTimeRunsToNow()
    {
        var chain = new SlotChain();
        chain.FanOut("Plan", "Merge", ("a", "Search"), ("b", "Search"));
        chain.Branches(
            ("a", "Search", new AgentSlotDecision.Complete(), AgentSlotStatus.Committed, 1, 2),
            ("b", "Search", null, AgentSlotStatus.Running, 1, 0));
        var fanOut = Assert.Single(AgentSteps.Build(chain.Slots, false, null).OfType<StepEntry.FanOut>());

        Assert.Null(fanOut.End);
        Assert.Equal((DateTimeOffset?)chain.Slots[2].EndedAt, fanOut.Lanes[0].End);
        Assert.Equal("10 s", AgentSlotText.Wall(fanOut, fanOut.Start!.Value.AddSeconds(10)));
        Assert.Equal("3m", AgentSlotText.Wall(fanOut, fanOut.Start!.Value.AddSeconds(190)));
    }

    [Fact]
    public void ABranchADrainEndsAtItsNodeStart_EndsItsLane_AndItsJoinReadsItSkipped()
    {
        var chain = new SlotChain();
        chain.FanOut("Plan", "Merge", ("a", "Search"), ("b", "Search"));
        var drained = new AgentSlotDecision.End(AgentRunStatus.Drained, ["Drain run"]);
        var branches = chain.Branches(
            ("a", "Search", new AgentSlotDecision.Complete(), AgentSlotStatus.Committed, 1, 4),
            ("b", "Search", drained, AgentSlotStatus.Committed, 0, 0.02));
        var (a, b) = (branches[0], branches[1]);
        var join = chain.Node("Merge", drained, attempts: 0, seconds: 0.02);

        var fanOut = Assert.Single(AgentSteps.Build(chain.Slots, false, null).OfType<StepEntry.FanOut>());

        Assert.Equal([a.EndedAt, b.EndedAt], fanOut.Lanes.Select(l => l.End));
        Assert.Equal(a.EndedAt, fanOut.End);
        Assert.Equal("4.0 s", AgentSlotText.Wall(fanOut, Fixtures.T0.AddDays(1)));
        Assert.Equal(
            [("a", BranchEnd.Completed), ("b", BranchEnd.Skipped)],
            AgentSteps.JoinOutcomes(join, chain.Slots).Select(o => (o.Branch, o.Outcome)));
    }

    [Theory]
    [InlineData(true, new[] { "1 Plan", "2 Search" })]
    [InlineData(false, new[] { "1 Plan" })]
    public void ANodeThatRanBeforeACancelEndedTheRun_IsAStepAndAVisit_AndAnEndBeforeItsNodeIsNeither(bool nodeRan, string[] steps)
    {
        var chain = new SlotChain();
        chain.Node("Plan", new AgentSlotDecision.Continue("Search"));
        var ended = chain.Node("Search", new AgentSlotDecision.End(AgentRunStatus.Cancelled, ["The run was cancelled."]) { NodeRan = nodeRan });

        Assert.Equal(steps, AgentSteps.Build(chain.Slots, showSystem: false, limit: null).Select(Describe));
        Assert.Equal(nodeRan, AgentSteps.VisitsOf(new GraphKey.Node("Search"), chain.Slots).Contains(ended));
    }

    [Fact]
    public void ACancelledBranch_ReadsSkipped_AsItsJoinReadIt_AndADrainedOneSaysSoInLowerCase()
    {
        var chain = new SlotChain();
        chain.FanOut("Plan", "Merge", ("a", "Search"), ("b", "Search"), ("c", "Search"));
        chain.Branches(
            ("a", "Search", new AgentSlotDecision.Complete(), AgentSlotStatus.Committed, 1, 4),
            ("b", "Search", null, AgentSlotStatus.Cancelled, 1, 0.5),
            ("c", "Search", new AgentSlotDecision.End(AgentRunStatus.Drained, ["Drain run"]), AgentSlotStatus.Committed, 0, 0.02));
        var join = chain.Node("Merge", new AgentSlotDecision.Complete());

        Assert.Equal(
            [("a", BranchEnd.Completed, null), ("b", BranchEnd.Skipped, "cancelled"), ("c", BranchEnd.Skipped, "run drained")],
            AgentSteps.JoinOutcomes(join, chain.Slots).Select(o => (o.Branch, o.Outcome, o.Reason)));
    }

    [Fact]
    public void AJoinThatRerunsAFailedJoin_StillReadsTheOutcomeOfEachBranch()
    {
        var chain = new SlotChain();
        chain.FanOut("Plan", "Merge", ("a", "Search"), ("b", "Search"));
        chain.Branches(
            ("a", "Search", new AgentSlotDecision.Complete(), AgentSlotStatus.Committed, 1, 4),
            ("b", "Search", new AgentSlotDecision.Complete(), AgentSlotStatus.Committed, 1, 3));
        var failed = chain.Node("Merge", null, AgentSlotStatus.Failed, attempts: 3);
        var rerun = chain.Node("Merge", new AgentSlotDecision.Complete()) with { RerunOf = failed.ExecutionId };
        IReadOnlyList<AgentSlotView> slots = [.. chain.Slots.SkipLast(1), rerun];

        Assert.Equal(
            [("a", BranchEnd.Completed), ("b", BranchEnd.Completed)],
            AgentSteps.JoinOutcomes(rerun, slots).Select(o => (o.Branch, o.Outcome)));
    }

    [Fact]
    public void ARunThatRecoveredByARerun_OpensOnItsLastStep_NotOnTheFailureItRecoveredFrom()
    {
        var chain = new SlotChain();
        chain.Node("Plan", new AgentSlotDecision.Continue("Search"));
        var failed = chain.Node("Search", null, AgentSlotStatus.Failed, attempts: 3);
        var rerun = chain.Node("Search", new AgentSlotDecision.Continue("Report")) with { RerunOf = failed.ExecutionId };
        var report = chain.Node("Report", new AgentSlotDecision.Complete());
        var run = Fixtures.Run(chain, AgentRunStatus.Completed);
        IReadOnlyList<AgentSlotView> recovered = [.. chain.Slots.Select(s => s.ExecutionId == rerun.ExecutionId ? rerun : s)];

        Assert.Equal(
            (report.ExecutionId, failed.ExecutionId),
            (AgentSteps.DefaultSelection(run, recovered), AgentSteps.DefaultSelection(run, chain.Slots)));
    }

    [Fact]
    public void AHeldBranch_KeepsItsLaneOpen()
    {
        var chain = new SlotChain();
        chain.FanOut("Plan", "Merge", ("a", "Search"), ("b", "Search"));
        chain.Branches(
            ("a", "Search", new AgentSlotDecision.Complete(), AgentSlotStatus.Committed, 1, 4),
            ("b", "Search", new AgentSlotDecision.Hold(AgentWaitReason.Paused, Fixtures.DisableId), AgentSlotStatus.Committed, 0, 0.02));

        var fanOut = Assert.Single(AgentSteps.Build(chain.Slots, false, null).OfType<StepEntry.FanOut>());

        Assert.Null(fanOut.Lanes[1].End);
        Assert.Null(fanOut.End);
    }

    [Fact]
    public void AnApproval_IsARowBeforeTheGovernedStepThatTookTheAnswer()
    {
        var research = Fixtures.Research();
        var wait = Assert.Single(AgentSteps.Build(research.Slots, false, null).OfType<StepEntry.ApprovalWait>());

        Assert.Equal(research.Slots[13], wait.Decider);
        Assert.Equal("waited 2h 14m for approval · approved", AgentSlotText.ApprovalLine(wait, research.Now));
    }

    [Fact]
    public void AnApprovalTheRunStillWaitsFor_SaysHowLongItWaited_AndWhenItExpires()
    {
        var refund = Fixtures.Refund();
        var entries = AgentSteps.Build(refund.Slots, false, null);

        Assert.Equal(["1 Triage", "2 LookupOrder", "3 ProposeRefund", "approval issue-refund", "4 issue-refund"], entries.Select(Describe));
        var wait = entries.OfType<StepEntry.ApprovalWait>().Single();
        Assert.Null(wait.AnsweredAt);
        Assert.Equal("waiting 47m for approval · expires in 47h 13m", AgentSlotText.ApprovalLine(wait, refund.Now));
    }

    [Fact]
    public void AnApprovalWaitThatEndedWithoutAnAnswer_StopsCounting_AndSaysHowItEnded()
    {
        var refund = Fixtures.Refund();
        var since = refund.Slots[^2].EndedAt!.Value;
        var cancelled = refund.Slots[^1] with { Status = AgentSlotStatus.Cancelled, EndedAt = since.AddMinutes(192) };
        var later = refund.Now.AddDays(5);

        Assert.Equal("waited 3h 12m for approval · cancelled", AgentSlotText.ApprovalLine(Approval([.. refund.Slots.SkipLast(1), cancelled]), later));
        Assert.Equal("waited 2d for approval · expired", AgentSlotText.ApprovalLine(Approval(refund.Slots), later));
    }

    [Theory]
    [InlineData("running", "waited 47m for approval · deciding")]
    [InlineData("budget", "waited 47m for approval · held by a budget")]
    [InlineData("budget, then approved", "waited 47m for approval · approved")]
    [InlineData("refused", "waited 47m for approval · refused: node missing")]
    public void AnApprovalWaitThatGotAnAnswer_SaysWhatTheGovernedStepDoesWithIt(string story, string line)
    {
        var refund = Fixtures.Refund();
        var answered = refund.Slots[^2].EndedAt!.Value.AddMinutes(47);
        var decider = refund.Slots[^1] with { Status = AgentSlotStatus.Running, Attempts = 1, StartedAt = answered };
        var asked = (AgentSlotDecision.AwaitApproval)refund.Slots[^2].Decision!;
        var held = decider with { Status = AgentSlotStatus.Committed, EndedAt = answered.AddSeconds(1), Decision = new AgentSlotDecision.Hold(AgentWaitReason.BudgetExhausted, null) };
        var resumed = decider with { ExecutionId = Guid.NewGuid(), Status = AgentSlotStatus.Queued, Attempts = 0, StartedAt = null };
        var approved = resumed with
        {
            Status = AgentSlotStatus.Committed, Attempts = 1, StartedAt = answered.AddHours(1), EndedAt = answered.AddHours(1),
            Decision = new AgentSlotDecision.Govern(asked.Effect, asked.ActionId, AgentEffectOutcome.Succeeded, null, "Notify"),
        };
        IReadOnlyList<AgentSlotView> tail = story switch
        {
            "running" => [decider],
            "budget" => [held, resumed],
            "refused" => [decider with { Status = AgentSlotStatus.Committed, EndedAt = answered.AddSeconds(1), Decision = new AgentSlotDecision.Refuse("Notify", "gone") }],
            _ => [held, approved],
        };

        Assert.Equal(line, AgentSlotText.ApprovalLine(Approval([.. refund.Slots.SkipLast(1), .. tail]), refund.Now.AddDays(1)));
    }

    [Fact]
    public void AHoldThatTheRunsCancelEnded_StopsCounting_AndSaysItWasCancelled()
    {
        var paused = Fixtures.Paused();
        var held = paused.Slots[1].EndedAt!.Value;
        var cancelled = paused.Slots[2] with { Status = AgentSlotStatus.Cancelled, EndedAt = held.AddHours(3) };

        var hold = AgentSteps.Build([.. paused.Slots.SkipLast(1), cancelled], false, null).OfType<StepEntry.HoldNote>().Single();

        Assert.Equal("paused 3h by disable 3d7a9e01 · cancelled", AgentSlotText.HoldLine(hold, null, paused.Now.AddDays(3)));
    }

    [Fact]
    public void ADelay_IsMeasuredFromTheDecisionThatAskedForIt_AndOneTheRunsCancelEnded_SaysSo()
    {
        var chain = new SlotChain();
        var asked = chain.Node("Check", new AgentSlotDecision.Delay(Fixtures.T0.AddMinutes(31), "Check"));
        var until = asked.EndedAt!.Value.AddMinutes(30);
        chain.Pause(TimeSpan.FromSeconds(1));
        chain.Pass(new AgentSlotDecision.Release(until, "Check"));
        var next = chain.Node("Check", null, AgentSlotStatus.Queued, due: until);
        var delay = AgentSteps.Build(chain.Slots, false, null).OfType<StepEntry.DelayNote>().Single();
        var cancelled = next with { Status = AgentSlotStatus.Cancelled, EndedAt = asked.EndedAt.Value.AddMinutes(12) };

        Assert.Equal("delay 30m requested", AgentSlotText.DelayLine(delay, until.AddHours(1)));
        Assert.Equal("delayed until " + AgentRunText.Clock(until) + " (in 10m)", AgentSlotText.DelayLine(delay, until.AddMinutes(-10)));
        Assert.Equal("delayed 12m · cancelled", AgentSlotText.DelayLine(delay with { Resumed = cancelled }, until.AddMinutes(-10)));
    }

    [Fact]
    public void AWaitRowThatStillWaits_CountsSecondsUnderAMinute_ThenReadsTheSameAcrossALiveRefreshTick()
    {
        var refund = Fixtures.Refund();
        var paused = Fixtures.Paused();
        var hold = AgentSteps.Build(paused.Slots, false, null).OfType<StepEntry.HoldNote>().Single();
        var young = refund.Slots[^2].EndedAt!.Value.AddSeconds(5);

        Assert.Equal(
            ("waiting 5 s for approval · expires in 2d", "waiting 9 s for approval · expires in 2d"),
            (AgentSlotText.ApprovalLine(Approval(refund.Slots), young), AgentSlotText.ApprovalLine(Approval(refund.Slots), young.AddSeconds(4))));
        foreach (var now in (DateTimeOffset[])[refund.Now, refund.Now.AddMinutes(30)])
        {
            Assert.Equal(AgentSlotText.ApprovalLine(Approval(refund.Slots), now), AgentSlotText.ApprovalLine(Approval(refund.Slots), now.AddSeconds(4)));
            Assert.Equal(AgentSlotText.HoldLine(hold, null, now), AgentSlotText.HoldLine(hold, null, now.AddSeconds(4)));
        }
    }

    private static StepEntry.ApprovalWait Approval(IReadOnlyList<AgentSlotView> slots)
        => AgentSteps.Build(slots, false, null).OfType<StepEntry.ApprovalWait>().Single();

    [Fact]
    public void ASlotThatOnlyWaitsForASignal_ShowsOnlyWithSystemSlots_AndShiftsTheNumbersAfterIt()
    {
        var slots = Fixtures.Quarantined().Slots;

        Assert.Equal(
            ["1 Plan", "fan-out: web 2, filings 3 → Evaluate", "4 Evaluate", "5 AskScope", "6 AskScope"],
            AgentSteps.Build(slots, showSystem: false, limit: null).Select(Describe));
        Assert.Equal(
            ["1 Plan", "fan-out: web 2, filings 3 → Evaluate", "4 Evaluate", "5 AskScope", "6 AskScope", "7 AskScope"],
            AgentSteps.Build(slots, showSystem: true, limit: null).Select(Describe));
    }

    [Fact]
    public void ASystemSlotThatRefusedTheNodeAfterIt_ShowsWithoutSystemSlots()
    {
        var chain = new SlotChain();
        chain.Node("Check", new AgentSlotDecision.Delay(Fixtures.T0.AddMinutes(31), "Notify"));
        var refused = chain.Pass(new AgentSlotDecision.Refuse("Notify", "gone"));

        Assert.Equal(refused, Assert.Single(AgentSteps.Build(chain.Slots, showSystem: false, limit: null).OfType<StepEntry.Step>(), s => s.Number == 2).Slot);
        Assert.Equal("Notify", AgentRunExecution.Name(refused));
    }

    [Fact]
    public void AHold_IsANoteThatNamesItsControl_AndHowLongItHeld()
    {
        var paused = Fixtures.Paused();
        var entries = AgentSteps.Build(paused.Slots, false, null);

        Assert.Equal(["1 Triage", "hold Paused", "2 LookupOrder"], entries.Select(Describe));
        var hold = entries.OfType<StepEntry.HoldNote>().Single();
        Assert.Equal((Fixtures.DisableId, paused.Slots[2]), (hold.ControlId, hold.Resumed));
        var match = new AgentControlMatch(
            Fixtures.DisableId, ControlVerb.Disable, AgentControlScope.Execution(paused.Slots[2].ExecutionId), AgentControlMode.Disable, null, "ops", "stale stock");
        Assert.Equal($"paused 29m by Disable execution {AgentRunText.Short(paused.Slots[2].ExecutionId)}", AgentSlotText.HoldLine(hold, match, paused.Now));
        Assert.Equal("paused 29m by disable 3d7a9e01", AgentSlotText.HoldLine(hold, null, paused.Now));
    }

    [Fact]
    public void AChildWait_IsARowNamingTheChildsAgent()
    {
        var entries = AgentSteps.Build(Fixtures.Child().Slots, false, null);

        Assert.Equal(["1 Start", "child kyc-check", "2 RunKyc", "child provision-workspace", "3 Provision"], entries.Select(Describe));
        Assert.Equal(
            [Fixtures.KycChild, Fixtures.ProvisionChild],
            entries.OfType<StepEntry.ChildRun>().Select(c => c.ChildRunId));
    }

    [Fact]
    public void AReleasedDelay_IsANoteBetweenTheChecks()
    {
        var delay = Fixtures.DelayLoop(checks: 3);
        var entries = AgentSteps.Build(delay.Slots, false, null);

        Assert.Equal(["1 Check", "delay", "2 Check", "delay", "3 Check"], entries.Select(Describe));
        Assert.Equal("delay 1h requested", AgentSlotText.DelayLine(entries.OfType<StepEntry.DelayNote>().First(), delay.Now));
        var last = entries.OfType<StepEntry.DelayNote>().Last();
        Assert.Equal("delayed until 11:00:01Z (in 48m)", AgentSlotText.DelayLine(last, last.Until.AddMinutes(-48)));
    }

    [Fact]
    public void ALimit_KeepsTheLatestSlots_BehindOneEarlierEntry_WithTheirNumbersUnchanged()
    {
        var slots = Fixtures.DelayLoop().Slots;

        var all = AgentSteps.Build(slots, false, null);
        var latest = AgentSteps.Build(slots, false, limit: 5);

        Assert.Equal(15, slots.Count);
        Assert.Equal(["earlier 10", "6 Check", "delay", "7 Check", "delay", "8 Check"], latest.Select(Describe));
        Assert.Equal(all.TakeLast(5).Select(Describe), latest.Skip(1).Select(Describe));
        Assert.Equal(all.Select(Describe), AgentSteps.Build(slots, false, limit: 15).Select(Describe));
    }

    [Fact]
    public void ALimitThatCutsIntoAFanOut_KeepsTheWholeFanOut()
    {
        var latest = AgentSteps.Build(Fixtures.Research().Slots, false, limit: 6);

        Assert.Equal(
            ["earlier 6", "fan-out: eu-oj 6, news 7, arxiv 8 → Evaluate", "9 Evaluate", "10 Draft", "approval publish-article", "11 publish-article", "12 Publish"],
            latest.Select(Describe));
    }

    [Fact]
    public void TheVisitPager_StepsThroughEveryVisitOfTheSameNode_OrTheSameGate()
    {
        var research = Fixtures.Research();
        var branch = research.Slots[3];
        var asking = research.Slots[12];
        var deciding = research.Slots[13];

        var visits = AgentSteps.Visits(branch, research.Slots);

        Assert.Equal(6, visits.Count);
        Assert.Equal(1, visits.ToList().IndexOf(branch));
        Assert.Equal([deciding], AgentSteps.Visits(deciding, research.Slots));
        Assert.Equal([asking], AgentSteps.Visits(asking, research.Slots));
        Assert.Equal([research.Slots[5], research.Slots[10]], AgentSteps.VisitsOf(new GraphKey.Node("Evaluate"), research.Slots));
    }

    [Fact]
    public void TheInspectorFirstShows_TheWaitsExecution_ElseTheFailedSlot_ElseTheLastNodeVisit()
    {
        var refund = Fixtures.Refund();
        var failed = Fixtures.Failed();
        var research = Fixtures.Research();
        var delay = Fixtures.DelayLoop();

        Assert.Equal(refund.Run.Wait!.ExecutionId, AgentSteps.DefaultSelection(refund.Run, refund.Slots));
        Assert.Equal(failed.Slots[1].ExecutionId, AgentSteps.DefaultSelection(failed.Run, failed.Slots));
        Assert.Equal(research.Slots[^1].ExecutionId, AgentSteps.DefaultSelection(research.Run, research.Slots));
        Assert.Equal(delay.Slots[^1].ExecutionId, AgentSteps.DefaultSelection(delay.Run, delay.Slots));
        Assert.Null(AgentSteps.DefaultSelection(refund.Run, []));
    }

    [Fact]
    public void TheInspectorFirstShows_TheSlotThatRunsNow_OverAToleratedBranchFailure_AndTheLatestFailure()
    {
        var survey = Fixtures.Survey();
        var running = survey.Slots.Take(survey.Slots.Count - 1)
            .Append(survey.Slots[^1] with { Status = AgentSlotStatus.Running, EndedAt = null, Decision = null }).ToList();
        var twice = survey.Slots.Append(survey.Slots[^1] with { ExecutionId = Guid.NewGuid(), Status = AgentSlotStatus.Failed }).ToList();

        Assert.Equal(running[^1].ExecutionId, AgentSteps.DefaultSelection(survey.Run with { Status = AgentRunStatus.Running }, running));
        Assert.Equal(twice[^1].ExecutionId, AgentSteps.DefaultSelection(survey.Run with { Status = AgentRunStatus.Failed }, twice));
    }

    [Fact]
    public void ARolledOverRun_OpensOnItsCurrentSegment_NotOnAnOldFailure()
    {
        var old = new SlotChain(Fixtures.T0, Guid.NewGuid());
        old.FanOut("Plan", "Merge", ("a", "Search"), ("b", "Explode"));
        old.Branches(
            ("a", "Search", new AgentSlotDecision.Complete(), AgentSlotStatus.Committed, 1, 1),
            ("b", "Explode", null, AgentSlotStatus.Failed, 2, 1));
        old.Node("Merge", new AgentSlotDecision.Continue("Report"));
        var current = new SlotChain(old.Clock, Guid.NewGuid());
        var report = current.Node("Report", new AgentSlotDecision.Complete());
        var run = Fixtures.Run(current, AgentRunStatus.Completed) with { Segments = [old.Segment, current.Segment] };

        Assert.Equal(report.ExecutionId, AgentSteps.DefaultSelection(run, [.. old.Slots, .. current.Slots]));
    }

    [Theory]
    [InlineData(AgentWaitReason.Paused, "paused by a disable: runs once it is lifted")]
    [InlineData(AgentWaitReason.Quarantined, "held by a quarantine: runs once it is released")]
    public void ABranchAControlHolds_IsTheSlotTheRunWaitsAt_EvenWhileASiblingRuns(AgentWaitReason reason, string text)
    {
        var chain = new SlotChain();
        chain.FanOut("Plan", "Merge", ("a", "Fetch"), ("b", "Search"));
        chain.Branches(
            ("a", "Fetch", null, AgentSlotStatus.Running, 1, 0),
            ("b", "Search", new AgentSlotDecision.Hold(reason, Fixtures.DisableId), AgentSlotStatus.Committed, 0, 0.02));
        chain.Node("Merge", null, AgentSlotStatus.Queued, due: DateTimeOffset.MaxValue);
        var resume = chain.Node("Search", null, AgentSlotStatus.Queued, branch: "b");
        var run = Fixtures.Run(chain, AgentRunStatus.Waiting, new AgentWait(reason, null));

        Assert.Equal(resume, AgentSteps.CurrentSlot(run, chain.Slots));
        Assert.Equal(resume.ExecutionId, AgentSteps.DefaultSelection(run, chain.Slots));
        Assert.Equal(text, string.Concat(AgentSlotText.Decision(resume, AgentSteps.WaitOf(run, chain.Slots), chain.Clock).Select(r => r.Text)));
        var graph = AgentGraph.Observe("Plan", ["Fetch", "Merge", "Plan", "Search"], chain.Slots, run);
        var badge = reason == AgentWaitReason.Paused ? HoldBadge.Paused : HoldBadge.Quarantined;
        Assert.Equal(
            [("node:Fetch", null, GraphNodeState.Running), ("node:Search", badge, GraphNodeState.Held)],
            graph.Nodes.Where(n => n.Key.Id is "node:Fetch" or "node:Search").Select(n => (n.Key.Id, n.Hold, n.State)));
    }

    [Fact]
    public void ANodeFilter_DimsEverySlotOfAnotherNode()
    {
        var research = Fixtures.Research();
        var filter = GraphKey.Parse("node:Search");

        var dimmed = research.Slots.Where(s => AgentSteps.IsDimmed(filter, s)).ToList();

        Assert.Equal(15 - 6, dimmed.Count);
        Assert.DoesNotContain(dimmed, s => s.Node == "Search");
        Assert.DoesNotContain(research.Slots, s => AgentSteps.IsDimmed(null, s));
        Assert.False(AgentSteps.IsDimmed(GraphKey.Parse("gate:publish-article"), research.Slots[12]));
    }

    [Fact]
    public void AJoin_ReadsTheOutcomeOfEachBranchOfItsFanOut()
    {
        var research = Fixtures.Research();
        var survey = Fixtures.Survey();

        Assert.Equal(
            [("eu-oj", BranchEnd.Completed, null), ("news", BranchEnd.Completed, null), ("arxiv", BranchEnd.Completed, null)],
            AgentSteps.JoinOutcomes(research.Slots[5], research.Slots).Select(o => (o.Branch, o.Outcome, o.Reason)));
        Assert.Equal(
            [("eu-oj", BranchEnd.Completed, null), ("news", BranchEnd.Completed, null), ("arxiv", BranchEnd.Failed, "arxiv rate-limited after 3 attempts")],
            AgentSteps.JoinOutcomes(research.Slots[10], research.Slots).Select(o => (o.Branch, o.Outcome, o.Reason)));
        Assert.Equal(
            [("web", BranchEnd.Completed), ("docs", BranchEnd.Completed), ("broken", BranchEnd.Failed)],
            AgentSteps.JoinOutcomes(survey.Slot(s => s.Node == "Merge"), survey.Slots).Select(o => (o.Branch, o.Outcome)));
        Assert.Empty(AgentSteps.JoinOutcomes(research.Slots[11], research.Slots));
        Assert.Empty(AgentSteps.JoinOutcomes(research.Slots[3], research.Slots));
    }

    private static string Describe(StepEntry entry) => entry switch
    {
        StepEntry.Step s => $"{s.Number} {s.Slot.Node ?? s.Slot.Effect}",
        StepEntry.FanOut f => $"fan-out: {string.Join(", ", f.Lanes.Select(l => $"{l.Branch} {string.Join(" ", l.Slots.Select(s => s.Number))}"))} → {f.Join}",
        StepEntry.ApprovalWait a => $"approval {a.Request.Effect}",
        StepEntry.HoldNote h => $"hold {h.Reason}",
        StepEntry.ChildRun c => $"child {c.Agent}",
        StepEntry.DelayNote => "delay",
        StepEntry.Earlier e => $"earlier {e.Slots}",
        _ => throw new ArgumentOutOfRangeException(nameof(entry)),
    };
}
