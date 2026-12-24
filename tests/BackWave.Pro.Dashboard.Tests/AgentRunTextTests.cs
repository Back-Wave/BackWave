using System.Text.Json;
using BackWave.Pro.Agents;
using BackWave.Storage;

namespace BackWave.Pro.Dashboard.Tests;

public sealed class AgentRunTextTests
{
    [Theory]
    [InlineData(null, "-")]
    [InlineData(-5_000d, "0 ms")]
    [InlineData(450d, "450 ms")]
    [InlineData(999.6, "1.0 s")]
    [InlineData(4_250d, "4.3 s")]
    [InlineData(9_960d, "10 s")]
    [InlineData(42_000d, "42 s")]
    [InlineData(59_600d, "1m")]
    [InlineData(185_000d, "3m 5s")]
    [InlineData(3 * 3_600_000d, "3h")]
    [InlineData(8_040_000d, "2h 14m")]
    [InlineData(48 * 3_600_000d, "2d")]
    [InlineData(49 * 3_600_000d, "2d 1h")]
    public void ADuration_ReadsInItsLargestUnits(double? milliseconds, string text)
        => Assert.Equal(text, AgentRunText.Duration(milliseconds is { } ms ? TimeSpan.FromMilliseconds(ms) : null));

    [Fact]
    public void Times_ReadInUtc()
    {
        var at = new DateTimeOffset(2026, 12, 16, 15, 30, 5, TimeSpan.FromHours(1));

        Assert.Equal("14:30:05Z", AgentRunText.Clock(at));
        Assert.Equal("-", AgentRunText.Clock(null));
        Assert.Equal("2026-12-16 14:30Z", AgentRunText.Date(at));
        Assert.Equal("5m ago", AgentRunText.Ago(at, at.AddMinutes(5)));
        Assert.Equal("91c2f0a7", AgentRunText.Short(Fixtures.QuarantineId));
    }

    [Fact]
    public void TheWaitLine_SaysWhatEachRunWaitsFor()
    {
        var quarantined = Fixtures.Quarantined();
        var hold = AgentRunText.HoldMatch(quarantined.Run, Fixtures.QuarantineDecision());
        var refund = Fixtures.Refund();
        var delay = Fixtures.DelayLoop();
        var paused = Fixtures.Paused();
        var failed = Fixtures.Failed();
        var child = Fixtures.Child();
        var signal = quarantined.Run with { Wait = quarantined.Run.Wait! with { Reason = AgentWaitReason.Signal } };

        Assert.Equal("quarantined by 91c2f0a7 · still waits for signal approve-scope", Line(quarantined, hold));
        Assert.Equal("quarantined · still waits for signal approve-scope", Line(quarantined, null));
        Assert.Equal("approval for issue-refund · expires in 47h 13m", Line(refund, null));
        Assert.Equal(
            $"next Check at {AgentRunText.Clock(delay.Run.Wait!.Until)} (in 48m)",
            AgentRunText.WaitLine(delay.Run, delay.Graph().Current, null, delay.Run.Wait.Until!.Value.AddMinutes(-48)));
        Assert.Equal("paused by a disable on its next node", Line(paused, null));
        Assert.Equal("child run 91d4c7e8", Line(child, null));
        Assert.Equal("signal approve-scope", AgentRunText.WaitLine(signal, null, null, quarantined.Now));
        Assert.Equal(failed.Run.FailureReason, Line(failed, null));
        Assert.Equal("", Line(Fixtures.Research(), null));
        Assert.Equal("running Respond", AgentRunText.WaitLine(failed.Run with { Status = AgentRunStatus.Running }, new GraphKey.Node("Respond"), null, failed.Now));

        static string Line(Scenario scenario, AgentControlMatch? hold) => AgentRunText.WaitLine(scenario.Run, scenario.Graph().Current, hold, scenario.Now);
    }

    [Fact]
    public void ThePausedWaitLine_NamesTheDisable_ThatHoldsTheRun()
    {
        var paused = Fixtures.Paused();
        var disable = new AgentControlDecision(AgentControlMode.Disable, [], ["Disable"])
        {
            Matches = [new AgentControlMatch(Fixtures.DisableId, ControlVerb.Disable, AgentControlScope.Run(paused.Run.RunId), AgentControlMode.Disable, null, "ops", "hotfix")],
        };

        var hold = AgentRunText.HoldMatch(paused.Run, disable);

        Assert.Equal(Fixtures.DisableId, hold?.ControlId);
        Assert.Equal("paused by disable 3d7a9e01 on its next node", AgentRunText.WaitLine(paused.Run, paused.Graph().Current, hold, paused.Now));
    }

    [Fact]
    public void TheHoldMatch_IsTheControlWhoseModeHoldsTheRun_AndNoneForARunNoControlHolds()
    {
        var quarantined = Fixtures.Quarantined();
        var decision = Fixtures.QuarantineDecision();

        Assert.Equal(Fixtures.QuarantineId, AgentRunText.HoldMatch(quarantined.Run, decision)?.ControlId);
        Assert.Null(AgentRunText.HoldMatch(quarantined.Run, null));
        Assert.Null(AgentRunText.HoldMatch(Fixtures.Refund().Run, decision));
        Assert.Null(AgentRunText.HoldMatch(Fixtures.Paused().Run, decision));
    }

    [Fact]
    public void TheHoldMatch_IsTheOldestControlThatHolds_AsTheEngineRecordsIt_AndNoneWhenTheListIsDeniedAndMoreThanOneHolds()
    {
        var paused = Fixtures.Paused();
        var (older, newer) = (Guid.Parse("f0000000-0000-4000-8000-000000000001"), Guid.Parse("00000000-0000-4000-8000-000000000002"));
        var decision = new AgentControlDecision(AgentControlMode.Disable, [], ["a", "b"])
        {
            Matches =
            [
                new AgentControlMatch(newer, ControlVerb.Disable, AgentControlScope.Run(paused.Run.RunId), AgentControlMode.Disable, null, "ops", "a"),
                new AgentControlMatch(older, ControlVerb.Disable, AgentControlScope.Definition("agent"), AgentControlMode.Disable, null, "ops", "b"),
            ],
        };
        AgentControl[] controls =
        [
            new(newer, ControlVerb.Disable, AgentControlScope.Run(paused.Run.RunId), null, "ops", "a", Fixtures.T0.AddMinutes(5), 9, null, null),
            new(older, ControlVerb.Disable, AgentControlScope.Definition("agent"), null, "ops", "b", Fixtures.T0, 4, null, null),
        ];

        Assert.Equal(older, AgentRunText.HoldMatch(paused.Run, decision, controls)?.ControlId);
        Assert.Null(AgentRunText.HoldMatch(paused.Run, decision, null));
    }

    [Fact]
    public void TheHoldMatch_OfARunHeldAtAHoldSlot_IsTheControlThatSlotCommitted_WithOrWithoutTheList()
    {
        var paused = Fixtures.Paused();
        var older = Guid.Parse("00000000-0000-4000-8000-000000000002");
        var decision = new AgentControlDecision(AgentControlMode.Disable, [], ["a", "b"])
        {
            Matches =
            [
                new AgentControlMatch(Fixtures.DisableId, ControlVerb.Disable, AgentControlScope.Run(paused.Run.RunId), AgentControlMode.Disable, null, "ops", "a"),
                new AgentControlMatch(older, ControlVerb.Disable, AgentControlScope.Definition("agent"), AgentControlMode.Disable, null, "ops", "b"),
            ],
        };
        AgentControl[] controls =
        [
            new(Fixtures.DisableId, ControlVerb.Disable, AgentControlScope.Run(paused.Run.RunId), null, "ops", "a", Fixtures.T0.AddMinutes(5), 9, null, null),
            new(older, ControlVerb.Disable, AgentControlScope.Definition("agent"), null, "ops", "b", Fixtures.T0, 4, null, null),
        ];

        Assert.Equal(
            (Fixtures.DisableId, Fixtures.DisableId),
            (AgentRunText.HoldMatch(paused.Run, decision, controls, paused.Slots)?.ControlId, AgentRunText.HoldMatch(paused.Run, decision, null, paused.Slots)?.ControlId));
    }

    [Theory]
    [InlineData(0d, "0 s", "1 s", "just now")]
    [InlineData(5_400d, "5 s", "6 s", "just now")]
    [InlineData(8_000d, "8 s", "8 s", "just now")]
    [InlineData(55_000d, "55 s", "55 s", "just now")]
    [InlineData(59_999d, "59 s", "1m", "just now")]
    [InlineData(60_000d, "1m", "1m", "1m ago")]
    [InlineData(89_000d, "1m", "1m", "1m ago")]
    [InlineData(90_000d, "1m", "2m", "1m ago")]
    [InlineData(185_000d, "3m", "3m", "3m ago")]
    [InlineData(7_259_000d, "2h", "2h 1m", "2h ago")]
    public void ALiveDuration_ReadsWholeSecondsUnderAMinute_ThenWholeMinutes(double milliseconds, string elapsed, string remaining, string ago)
    {
        var span = TimeSpan.FromMilliseconds(milliseconds);

        Assert.Equal((elapsed, remaining, ago), (AgentRunText.Elapsed(span), AgentRunText.Remaining(span), AgentRunText.Ago(Fixtures.T0, Fixtures.T0 + span)));
    }

    [Theory]
    [InlineData("1.23:30:00", "47h 30m")]
    [InlineData("1.23:59:20", "47h 59m")]
    [InlineData("1.23:59:50", "2d")]
    [InlineData("2.00:29:00", "2d")]
    [InlineData("2.00:31:00", "2d 1h")]
    [InlineData("6.23:55:00", "7d")]
    [InlineData("6.23:25:00", "6d 23h")]
    public void TimeLeft_RoundsToTheLastUnitItShows(string span, string remaining)
        => Assert.Equal(remaining, AgentRunText.Remaining(TimeSpan.Parse(span, System.Globalization.CultureInfo.InvariantCulture)));

    [Fact]
    public void ABudgetWithAZeroLimit_ShowsWhatItOverran()
    {
        var over = AgentRunText.BudgetMeter(Budget(AgentBudgetScope.Global, 0, 5), Guid.NewGuid());
        var past = AgentRunText.BudgetMeter(Budget(AgentBudgetScope.Global, 10, 15), Guid.NewGuid());

        Assert.Equal((true, (double?)null, 100d, MeterTone.Red), (over.Over, over.Percent, over.FillPercent, over.Tone));
        Assert.Equal((true, (double?)150, 100d), (past.Over, past.Percent, past.FillPercent));
    }

    [Fact]
    public void AQuarantinesRuns_CountTheRunItHolds_WhileThatRunStillWaitsForItsSignal()
    {
        var quarantined = Fixtures.Quarantined();
        var quarantine = Fixtures.QuarantineDecision().Matches[1];
        var revoke = Fixtures.QuarantineDecision().Matches[0];
        var (other, another) = (Guid.NewGuid(), Guid.NewGuid());

        Assert.Equal("1", AgentRunText.HeldRuns([], false, quarantined.Run, quarantine));
        Assert.Equal("1", AgentRunText.HeldRuns([quarantined.Run.RunId], false, quarantined.Run, quarantine));
        Assert.Equal("3", AgentRunText.HeldRuns([other, other, another], false, quarantined.Run, quarantine));
        Assert.Equal("3+", AgentRunText.HeldRuns([other, another], true, quarantined.Run, quarantine));
        Assert.Equal("0", AgentRunText.HeldRuns([], false, quarantined.Run, revoke));
        Assert.Equal("1", AgentRunText.HeldRuns([other], false, Fixtures.Research().Run, quarantine));
    }

    [Fact]
    public void AnActionHash_ReadsInlineAsItsFirst6AndLast4Digits_AfterItsPrefix()
    {
        Assert.Equal("3851a6…5ee1", AgentRunText.ShortHash("3851a6cec1453942c70169ce3c712efa584b8a27a88b32e04b955e1ddcfe5ee1"));
        Assert.Equal("sha256:4be0c2…77a9", AgentRunText.ShortHash("sha256:4be0c2d1e9f07a3b5c8d2e6f1a4b7c9d0e3f5a8b1c4d7e0f2a5b8c1d4e77a9"));
        Assert.Equal("sha256:4be0c2", AgentRunText.ShortHash("sha256:4be0c2"));
        Assert.Equal("4be0c2d1e9f0", AgentRunText.ShortHash("4be0c2d1e9f0"));
    }

    [Fact]
    public void ABudgetMeter_NamesItsScope()
    {
        var runId = Guid.NewGuid();
        var parent = Guid.Parse("7f3c2a91-0be4-4c2e-9d61-55a0c1e3b7d2");

        Assert.Equal(
            ["this run", "run 7f3c2a91", "tenant=acme", "agent research", "global"],
            new[]
            {
                AgentBudgetScope.Run(runId), AgentBudgetScope.Run(parent), AgentBudgetScope.Attribute("tenant", "acme"), AgentBudgetScope.Definition("research"),
                AgentBudgetScope.Global,
            }.Select(scope => AgentRunText.BudgetMeter(Budget(scope, 10, 1), runId).Label));
    }

    [Theory]
    [InlineData(74L, "Green")]
    [InlineData(75L, "Amber")]
    [InlineData(89L, "Amber")]
    [InlineData(90L, "Red")]
    [InlineData(120L, "Red")]
    public void ABudgetMeter_TurnsAmberAt75Percent_AndRedAt90(long consumed, string tone)
    {
        var meter = AgentRunText.BudgetMeter(Budget(AgentBudgetScope.Global, 100, consumed), Guid.NewGuid());

        Assert.Equal((Enum.Parse<MeterTone>(tone), (double?)consumed, Math.Min(consumed, 100d)), (meter.Tone, meter.Percent, meter.FillPercent));
    }

    [Fact]
    public void ABudgetMeter_ShowsItsReservation_AndABudgetWithNoLimitOnlyCounts()
    {
        var reserved = AgentRunText.BudgetMeter(Budget(AgentBudgetScope.Global, 1000, 0, reserved: 480), Guid.NewGuid());
        var counting = AgentRunText.BudgetMeter(Budget(AgentBudgetScope.Global, null, 120, mode: BudgetMode.Soft), Guid.NewGuid());
        var full = AgentRunText.BudgetMeter(Budget(AgentBudgetScope.Global, 0, 0), Guid.NewGuid());

        Assert.Equal(("usd", "Hard", 0d, 48d, MeterTone.Green), (reserved.Unit, reserved.Mode, reserved.FillPercent, reserved.ReservedPercent, reserved.Tone));
        Assert.Equal(((double?)null, "Soft", MeterTone.Green, 0d), (counting.Percent, counting.Mode, counting.Tone, counting.FillPercent));
        Assert.Equal((100d, MeterTone.Red), (full.Percent, full.Tone));
    }

    [Fact]
    public void TheNodeExecutionsMeter_CountsAgainstTheRunsLimit_AndIsAbsentWithoutOne()
    {
        var run = Fixtures.Research().Run;

        var meter = AgentRunText.NodeExecutionsMeter(run)!;

        Assert.Equal(("node executions", "MaxNodeExecutions", "run limit", 12L, (long?)60, 20d), (meter.Label, meter.Unit, meter.Mode, meter.Consumed, meter.Limit, meter.Percent));
        Assert.Null(AgentRunText.NodeExecutionsMeter(run with { MaxNodeExecutions = null }));
    }

    [Fact]
    public void AStateDiff_ListsEachTopLevelMember_AsSameAddedRemovedOrChanged()
    {
        var before = Json("""{"round":1,"findings":["a","b"],"draft":"x","wideScope":false}""");
        var after = Json("""{"round":1,"findings":["a","b","c"],"wideScope":false,"published":null}""");

        Assert.Equal(
            [
                new DiffRow("round", DiffKind.Same, "1", "1"),
                new DiffRow("findings", DiffKind.Changed, """["a","b"]""", """["a","b","c"]"""),
                new DiffRow("draft", DiffKind.Removed, "\"x\"", null),
                new DiffRow("wideScope", DiffKind.Same, "false", "false"),
                new DiffRow("published", DiffKind.Added, null, "null"),
            ],
            AgentRunText.Diff(before, after));
    }

    [Fact]
    public void AStateDiff_WithNoStateBefore_AddsEveryMember_AndAStateThatIsNotAnObjectIsOneMember()
    {
        Assert.Equal([DiffKind.Added, DiffKind.Added], AgentRunText.Diff(null, Json("""{"a":1,"b":2}""")).Select(r => r.Kind));
        Assert.Equal([new DiffRow("$", DiffKind.Changed, "[1]", "[2]")], AgentRunText.Diff(Json("[1]"), Json("[2]")));
        Assert.Empty(AgentRunText.Diff(null, null));
    }

    [Fact]
    public void AGovernedSlotsStateDiff_IsEmpty_BecauseAGovernedStepKeepsTheState()
    {
        var research = Fixtures.Research();
        var output = Json("""{"round":2,"draft":"x"}""");

        Assert.Empty(AgentRunText.StateDiff(research.Slots[13], null, output));
        Assert.Equal([DiffKind.Added, DiffKind.Added], AgentRunText.StateDiff(research.Slots[11], null, output).Select(r => r.Kind));
        Assert.Empty(AgentRunText.StateDiff(research.Slots[11], output, null));
    }

    [Fact]
    public void AJsonValue_IsCompact_UntilItIsLongerThan120Characters_AndKeepsItsText()
    {
        var shortValue = Json("""{ "url": "https://cms.acme.io/briefs/<gpai>", "ok": true }""");
        var longValue = Json($$"""{"text":"{{new string('a', 130)}}"}""");

        Assert.Equal("""{"url":"https://cms.acme.io/briefs/<gpai>","ok":true}""", AgentRunText.Json(shortValue));
        Assert.Contains('\n', AgentRunText.Json(longValue));
    }

    [Fact]
    public void TheAttempts_OfAJob_ComeFromItsTransitions()
    {
        IReadOnlyList<JobTransition> history =
        [
            Fixtures.Transition(0, 0, JobState.Scheduled, 0),
            Fixtures.Transition(1, 1, JobState.Leased, 1),
            Fixtures.Transition(2, 2, JobState.Scheduled, 1, "HttpRequestException: 429"),
            Fixtures.Transition(4, 6, JobState.Succeeded, 2),
            Fixtures.Transition(3, 5, JobState.Leased, 2),
        ];

        Assert.Equal(
            [
                new AttemptRow(1, AttemptOutcome.Failed, Fixtures.T0.AddMinutes(1), Fixtures.T0.AddMinutes(2), "HttpRequestException: 429"),
                new AttemptRow(2, AttemptOutcome.Succeeded, Fixtures.T0.AddMinutes(5), Fixtures.T0.AddMinutes(6), null),
            ],
            AgentRunText.Attempts(history));
    }

    [Fact]
    public void TheLastAttempt_RunsUntilATransitionEndsIt_AndADeadLetterFailsIt()
    {
        var running = AgentRunText.Attempts([Fixtures.Transition(0, 0, JobState.Scheduled, 0), Fixtures.Transition(1, 1, JobState.Leased, 1)]);
        var dead = AgentRunText.Attempts([Fixtures.Transition(0, 1, JobState.Leased, 5), Fixtures.Transition(1, 2, JobState.DeadLettered, 5, "Timeout")]);
        var lost = AgentRunText.Attempts([Fixtures.Transition(0, 1, JobState.Leased, 1), Fixtures.Transition(1, 9, JobState.Scheduled, 1)]);

        Assert.Equal((AttemptOutcome.Running, (DateTimeOffset?)null), (running.Single().Outcome, running.Single().Ended));
        Assert.Equal((5, AttemptOutcome.Failed, "Timeout"), (dead.Single().Number, dead.Single().Outcome, dead.Single().FailureDetail));
        Assert.Equal(AttemptOutcome.Interrupted, lost.Single().Outcome);
    }

    private static AgentBudgetView Budget(AgentBudgetScope scope, long? limit, long consumed, long reserved = 0, BudgetMode mode = BudgetMode.Hard)
        => new() { Scope = scope, Unit = "usd", Mode = mode, Limit = limit, Consumed = consumed, Reserved = reserved };

    private static JsonElement Json(string text) => JsonDocument.Parse(text).RootElement;

    public static TheoryData<string, AgentRunStatus, AgentWaitReason?, bool, string> NoticesOnThisRun() => new()
    {
        { nameof(AgentRunNotice.Approved), AgentRunStatus.Completed, null, false, "The approval is posted. This run ended as Completed." },
        { nameof(AgentRunNotice.Approved), AgentRunStatus.Waiting, AgentWaitReason.Approval, true, "The approval is posted. This run takes it at its next step." },
        { nameof(AgentRunNotice.Rejected), AgentRunStatus.Waiting, AgentWaitReason.Quarantined, true, "The rejection is posted. This run takes it when the hold ends." },
        { nameof(AgentRunNotice.Approved), AgentRunStatus.Running, null, false, "The approval is posted. This run took it and goes on." },
        { nameof(AgentRunNotice.Applied), AgentRunStatus.Waiting, AgentWaitReason.Quarantined, false, "The control is applied. This run is held now." },
        { nameof(AgentRunNotice.Applied), AgentRunStatus.Cancelled, null, false, "The control is applied. This run ended as Cancelled." },
        { nameof(AgentRunNotice.Applied), AgentRunStatus.Waiting, AgentWaitReason.Signal, false, "The control is applied. This run sees it at its next node start." },
        { nameof(AgentRunNotice.Released), AgentRunStatus.Waiting, AgentWaitReason.Signal, false, "The quarantine is released. This run is back at its wait." },
        { nameof(AgentRunNotice.Released), AgentRunStatus.Waiting, AgentWaitReason.Paused, false, "The quarantine is released. Another control still holds this run." },
        { nameof(AgentRunNotice.Lifted), AgentRunStatus.Running, null, false, "The control is lifted. This run goes on." },
        { nameof(AgentRunNotice.BudgetSet), AgentRunStatus.Waiting, AgentWaitReason.BudgetExhausted, false, "The budget's limit is set. This run still waits: a budget is still too low for its next effect." },
        { nameof(AgentRunNotice.BudgetSet), AgentRunStatus.Running, null, false, "The budget's limit is set. This run goes on." },
        { nameof(AgentRunNotice.ReasonRequired), AgentRunStatus.Completed, null, false, "A reason is required. Nothing changed." },
    };

    [Theory]
    [MemberData(nameof(NoticesOnThisRun))]
    public void ANotice_SaysWhatTheActionMeansForThisRun_InTheStateTheRunIsInNow(
        string notice, AgentRunStatus status, AgentWaitReason? reason, bool approvalPending, string text)
    {
        var wait = reason is { } why
            ? new AgentWait(why, null) { Approval = approvalPending ? new AgentPendingApproval(Guid.NewGuid(), "page.refund", "hash", default) : null }
            : null;

        Assert.Equal(text, AgentRunNotices.Text(Enum.Parse<AgentRunNotice>(notice), Fixtures.Run(new SlotChain(), status, wait)));
    }
}
