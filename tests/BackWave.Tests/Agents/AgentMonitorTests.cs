using System.Text.Json;
using BackWave.Jobs;
using BackWave.Monitor;
using BackWave.Pro.Agents;
using BackWave.Storage;
using Microsoft.Extensions.DependencyInjection;

namespace BackWave.Tests.Agents;

public sealed class AgentMonitorTests
{
    private const string Cents = "cents";

    private static readonly AgentBranchRoute[] SurveyRoutes = [new("web", "Search"), new("docs", "Search"), new("broken", "Explode")];

    private static void ViewRuns(AgentControlGates gates) => gates.AuthorizeViewRuns = (_, _) => ValueTask.FromResult(true);

    private static void ViewEverything(AgentControlGates gates)
    {
        AgentTestHost.AllowEverything(gates);
        gates.AuthorizeViewRuns = gates.AuthorizeViewRunState = (_, _) => ValueTask.FromResult(true);
    }

    private static AgentControlRequest Control(ControlVerb verb, AgentControlScope scope)
        => new() { Verb = verb, Scope = scope, Actor = "alice", Reason = "incident" };

    private static AgentStartOptions Tenant(string tenant) => new() { Attributes = ScopeAttributes.Empty.With("tenant", tenant) };

    private static Action<Type, AgentOptions> For<TAgent>(Action<AgentOptions> configure)
        => (type, options) =>
        {
            if (type == typeof(TAgent))
            {
                configure(options);
            }
        };

    private static void Approvals(GovernanceBuilder governance) => governance
        .Effect<IssueRefund, RefundReceipt, RefundHandler>()
        .Policy<IssueRefund>(
            "refund-limit",
            r => r.Effect.Amount <= 100m || r.Approver is not null
                ? PolicyDecision.Allow
                : PolicyDecision.RequireApproval($"a refund of {r.Effect.Amount} is over 100"));

    private static Action<GovernanceBuilder> Spending(Action<GovernanceBuilder>? budgets = null) => governance =>
    {
        AgentTestHost.DefaultGovernance(governance);
        governance.Spend<IssueRefund, RefundReceipt>(Cents, e => (long)(e.Amount * 100), r => (long)(r.Amount * 100));
        budgets?.Invoke(governance);
    };

    private static async Task<IReadOnlyList<Guid>> InsertedAsync(AgentTestHost host, Guid segment)
        => [.. (await host.Harness.Store.GetWorkflowAsync(segment))!.Members.OrderBy(m => m.Sequence).Select(m => m.JobId)];

    private static async Task<IReadOnlyList<AgentSlotView>> ReadAllAsync(AgentTestHost host, Guid runId, Guid? segment = null, int limit = 100)
    {
        var page = (await host.Monitor.ListSlotsAsync(runId, new AgentSlotQuery { Segment = segment, Limit = limit }))!;
        var slots = new List<AgentSlotView>(page.Slots);
        while (page.Next is { } next)
        {
            Assert.Equal(limit, page.Slots.Count);
            page = (await host.Monitor.ListSlotsAsync(runId, new AgentSlotQuery { Segment = page.Segment, After = next, Limit = limit }))!;
            slots.AddRange(page.Slots);
        }
        return slots;
    }

    private static async Task DeniedAsync(Func<Task> read, string gate)
        => Assert.Contains(gate, (await Assert.ThrowsAsync<UnauthorizedAccessException>(read)).Message, StringComparison.Ordinal);

    [Fact]
    public async Task TheSlotsOfAFanOut_ShowTheFanOut_TheFork_EachBranchWithItsName_AndTheJoin_InTheOrderTheRunAppendedThem()
    {
        var host = new AgentTestHost(maxAttempts: 2, gates: ViewRuns);
        var runId = await host.Agents.StartAsync<SurveyAgent, SurveyState>(new SurveyState("", []));
        await host.DrainAsync();
        var run = (await host.Agents.GetRunAsync(runId))!;

        var page = (await host.Monitor.ListSlotsAsync(runId))!;

        Assert.Equal((runId, (Guid?)null), (page.Segment, page.Next));
        Assert.Equal(await InsertedAsync(host, runId), page.Slots.Select(s => s.ExecutionId));
        Assert.Equal(
            [
                (AgentSlotKind.Node, "Plan", null, AgentSlotStatus.Committed),
                (AgentSlotKind.PassThrough, null, null, AgentSlotStatus.Committed),
                (AgentSlotKind.Node, "Search", "web", AgentSlotStatus.Committed),
                (AgentSlotKind.Node, "Search", "docs", AgentSlotStatus.Committed),
                (AgentSlotKind.Node, "Explode", "broken", AgentSlotStatus.Failed),
                (AgentSlotKind.Node, "Merge", null, AgentSlotStatus.Committed),
                (AgentSlotKind.Node, "Report", null, AgentSlotStatus.Committed),
            ],
            page.Slots.Select(s => (s.Kind, s.Node, s.Branch, s.Status)));
        Assert.Equal(run.History.Select(h => h.ExecutionId), page.Slots.Where(s => s.Kind == AgentSlotKind.Node).Select(s => s.ExecutionId));
        var fanOut = Assert.IsType<AgentSlotDecision.FanOut>(page.Slots[0].Decision);
        Assert.Equal(SurveyRoutes, fanOut.Branches);
        Assert.Equal("Merge", fanOut.Join);
        var fork = Assert.IsType<AgentSlotDecision.Fork>(page.Slots[1].Decision);
        Assert.Equal(SurveyRoutes, fork.Branches);
        Assert.Equal("Merge", fork.Join);
        Assert.Equal(
            [new AgentSlotDecision.Complete(), new AgentSlotDecision.Complete(), null, new AgentSlotDecision.Continue("Report"), new AgentSlotDecision.Complete()],
            page.Slots.Skip(2).Select(s => s.Decision));
        var broken = page.Slots[4];
        Assert.Equal(2, broken.Attempts);
        Assert.Equal((await host.Harness.Store.GetJobAsync(broken.ExecutionId))!.TerminalAt, broken.EndedAt);
        Assert.All(page.Slots, s => Assert.Equal(runId, s.Segment));
        Assert.All(page.Slots, s => Assert.Null(s.Effect));
        Assert.Contains("\"kind\":\"FanOut\"", JsonSerializer.Serialize(page, new JsonSerializerOptions(JsonSerializerDefaults.Web)), StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheSlotsOfARunThatWaitsForAnApproval_ShowTheProposal_TheApprovalItAsked_AndTheGovernedSlotThatWaits()
    {
        var host = new AgentTestHost(gates: ViewEverything, governance: Approvals);
        var runId = await host.Agents.StartAsync<RefundAgent, RefundState>(new RefundState("order-7", 500m));
        await host.DrainAsync();
        var wait = (await host.Agents.GetRunAsync(runId))!.Wait!;

        var slots = (await host.Monitor.ListSlotsAsync(runId))!.Slots;

        Assert.Equal((AgentSlotKind.Node, "Propose", AgentSlotStatus.Committed), (slots[0].Kind, slots[0].Node, slots[0].Status));
        Assert.Equal(new AgentSlotDecision.Propose("payments.refund", "Report"), slots[0].Decision);
        var waiting = slots[^1];
        Assert.Equal(
            (wait.ExecutionId, AgentSlotKind.Governed, "payments.refund", AgentSlotStatus.Queued, (AgentSlotDecision?)null),
            (waiting.ExecutionId, waiting.Kind, waiting.Effect, waiting.Status, waiting.Decision));
        var asking = slots.Skip(1).SkipLast(1).ToList();
        Assert.NotEmpty(asking);
        Assert.All(asking, slot =>
        {
            Assert.Equal((AgentSlotKind.Governed, (string?)null, "payments.refund", AgentSlotStatus.Committed), (slot.Kind, slot.Node, slot.Effect, slot.Status));
            var asked = Assert.IsType<AgentSlotDecision.AwaitApproval>(slot.Decision);
            Assert.Equal(
                ("payments.refund", wait.Approval!.ActionId, wait.Approval.ActionHash, wait.Until),
                (asked.Effect, asked.ActionId, asked.ActionHash, (DateTimeOffset?)asked.Deadline));
            Assert.Equal(["payments.refund"], asked.Required);
        });
        var proposed = (await host.Monitor.GetSlotStatesAsync(runId, slots[0].ExecutionId))!;
        Assert.Equal(new RefundState("order-7", 500m), proposed.Input!.Value.Deserialize(AgentTestJson.Default.RefundState));
        Assert.Equal(new RefundState("order-7", 500m), proposed.Output!.Value.Deserialize(AgentTestJson.Default.RefundState));
        Assert.Equal(new AgentSlotStates(null, null), await host.Monitor.GetSlotStatesAsync(runId, slots[1].ExecutionId));
    }

    [Fact]
    public async Task TheSlotsOfARunThatEndsItsEffect_ShowTheGovernedOutcome()
    {
        var host = new AgentTestHost(gates: ViewRuns);
        var allowed = await host.Agents.StartAsync<RefundAgent, RefundState>(new RefundState("order-7", 40m));
        var denied = await host.Agents.StartAsync<RefundAgent, RefundState>(new RefundState("order-8", 500m));
        await host.DrainAsync();

        var succeeded = Assert.IsType<AgentSlotDecision.Govern>((await host.Monitor.ListSlotsAsync(allowed))!.Slots[1].Decision);
        var refused = Assert.IsType<AgentSlotDecision.Govern>((await host.Monitor.ListSlotsAsync(denied))!.Slots[1].Decision);

        Assert.Equal(("payments.refund", AgentEffectOutcome.Succeeded, "Report"), (succeeded.Effect, succeeded.Outcome, succeeded.Next));
        Assert.Equal((AgentEffectOutcome.Denied, "Report"), (refused.Outcome, refused.Next));
        Assert.Contains("over 100", refused.Reason, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(ControlVerb.Quarantine, AgentWaitReason.Quarantined)]
    [InlineData(ControlVerb.Disable, AgentWaitReason.Paused)]
    public async Task TheSlotThatAControlHolds_ShowsTheHold_WithTheControlsId(ControlVerb verb, AgentWaitReason reason)
    {
        var host = new AgentTestHost(gates: ViewEverything);
        var runId = await host.Agents.StartAsync<CounterAgent, CountState>(new CountState(1, 3));
        var root = await host.RunAttemptWithoutOutcomeAsync("w1");
        await host.Harness.Store.ReportOutcomeAsync(root.Job.JobId, root.WorkerId, root.Job.Attempt, new JobOutcome.Success(), host.Harness.Now, output: root.Output);
        var control = await host.Operator.ApplyControlAsync(Control(verb, AgentControlScope.Run(runId)));
        await host.DrainAsync();

        var slots = (await host.Monitor.ListSlotsAsync(runId))!.Slots;

        Assert.Equal(
            [
                (AgentSlotStatus.Committed, new AgentSlotDecision.Continue("Count")),
                (AgentSlotStatus.Committed, new AgentSlotDecision.Hold(reason, control.ControlId)),
                (AgentSlotStatus.Queued, null),
            ],
            slots.Select(s => (s.Status, s.Decision)));
        Assert.All(slots, s => Assert.Equal((AgentSlotKind.Node, "Count"), (s.Kind, s.Node)));
    }

    [Fact]
    public async Task TheSlotThatABudgetHolds_ShowsTheHold_WithNoControlId()
    {
        var host = new AgentTestHost(gates: ViewRuns, governance: Spending(), agentOptions: For<RefundAgent>(o => o.Budget(Cents, BudgetMode.Hard, 3_000)));
        var runId = await host.Agents.StartAsync<RefundAgent, RefundState>(new RefundState("order-7", 40m));
        await host.DrainAsync();

        var slots = (await host.Monitor.ListSlotsAsync(runId))!.Slots;

        Assert.Equal(new AgentSlotDecision.Hold(AgentWaitReason.BudgetExhausted, null), slots[1].Decision);
        Assert.Equal((AgentSlotKind.Governed, AgentSlotStatus.Queued), (slots[^1].Kind, slots[^1].Status));
    }

    [Fact]
    public async Task TheSlotsOfARolledOverRun_AreReadOneKeptSegmentAtATime_AndTheCurrentOneWhenNoneIsNamed()
    {
        var host = new AgentTestHost(gates: ViewRuns, agentOptions: For<CounterAgent>(o => o.Limits(l => l.NodesPerSegment = 1)));
        var runId = await host.Agents.StartAsync<CounterAgent, CountState>(new CountState(1, 3));
        var other = await host.Agents.StartAsync<CounterAgent, CountState>(new CountState(1, 1));
        await host.DrainAsync();
        var segments = (await host.Agents.GetRunAsync(runId))!.Segments;
        Assert.Equal(3, segments.Count);

        var read = new List<IReadOnlyList<AgentSlotView>>();
        foreach (var segment in segments)
        {
            read.Add(await ReadAllAsync(host, runId, segment, limit: 1));
        }

        Assert.Equal([AgentSlotKind.Node, AgentSlotKind.PassThrough], read[0].Select(s => s.Kind));
        Assert.Equal(new AgentSlotDecision.RollOver(segments[1]), read[0][1].Decision);
        Assert.Equal([AgentSlotKind.Node, AgentSlotKind.PassThrough], read[1].Select(s => s.Kind));
        Assert.Equal(new AgentSlotDecision.RollOver(segments[2]), read[1][1].Decision);
        Assert.Equal(new AgentSlotDecision.Complete(), Assert.Single(read[2]).Decision);
        for (var i = 0; i < segments.Count; i++)
        {
            Assert.Equal(await InsertedAsync(host, segments[i]), read[i].Select(s => s.ExecutionId));
            Assert.All(read[i], s => Assert.Equal(segments[i], s.Segment));
        }
        var current = (await host.Monitor.ListSlotsAsync(runId))!;
        Assert.Equal((segments[2], read[2][0].ExecutionId), (current.Segment, Assert.Single(current.Slots).ExecutionId));
        Assert.Null(await host.Monitor.ListSlotsAsync(runId, new AgentSlotQuery { Segment = other }));
        Assert.Null(await host.Monitor.ListSlotsAsync(runId, new AgentSlotQuery { Segment = Guid.NewGuid() }));
    }

    [Fact]
    public async Task TheSlotOfARerun_NamesTheExecutionItRunsAgain()
    {
        var host = new AgentTestHost(gates: ViewEverything);
        host.Gate.HonorTheToken();
        var runId = await host.Agents.StartAsync<RerunAgent, RerunState>(new RerunState(0));
        var root = Assert.Single(await host.SlotsAsync(runId)).JobId;
        await host.Harness.RunDueAsync();

        var rerun = (await host.Operator.RerunAsync(root, "alice", "stuck")).RerunId!.Value;
        await host.DrainAsync();

        var slots = (await host.Monitor.ListSlotsAsync(runId))!.Slots;
        Assert.Equal(
            [(root, "Work", AgentSlotStatus.Cancelled, (Guid?)null), (rerun, "Work", AgentSlotStatus.Committed, root)],
            slots.Take(2).Select(s => (s.ExecutionId, s.Node, s.Status, s.RerunOf)));
        var run = (await host.Agents.GetRunAsync(runId))!;
        Assert.Equal(
            run.History.Select(h => (h.ExecutionId, h.Node, h.RerunOf)),
            slots.Where(s => run.History.Any(h => h.ExecutionId == s.ExecutionId)).Select(s => (s.ExecutionId, s.Node!, s.RerunOf)));
    }

    [Fact]
    public async Task ThePagesOfASegment_EachStartAfterTheLastSlotOfThePageBefore_AndTheLastHasNoNext()
    {
        var host = new AgentTestHost(gates: ViewRuns);
        var runId = await host.Agents.StartAsync<CounterAgent, CountState>(new CountState(1, 5));
        await host.DrainAsync();
        var all = (await host.Monitor.ListSlotsAsync(runId))!;
        Assert.Equal(5, all.Slots.Count);
        Assert.Null(all.Next);

        var first = (await host.Monitor.ListSlotsAsync(runId, new AgentSlotQuery { Limit = 2 }))!;
        var second = (await host.Monitor.ListSlotsAsync(runId, new AgentSlotQuery { After = first.Next, Limit = 2 }))!;
        var third = (await host.Monitor.ListSlotsAsync(runId, new AgentSlotQuery { After = second.Next, Limit = 2 }))!;

        Assert.Equal(all.Slots, [.. first.Slots, .. second.Slots, .. third.Slots]);
        Assert.Equal((first.Slots[^1].ExecutionId, second.Slots[^1].ExecutionId, (Guid?)null), (first.Next, second.Next, third.Next));
        var exact = (await host.Monitor.ListSlotsAsync(runId, new AgentSlotQuery { After = all.Slots[3].ExecutionId, Limit = 1 }))!;
        Assert.Equal((all.Slots[4], (Guid?)null), (Assert.Single(exact.Slots), exact.Next));
        Assert.Empty((await host.Monitor.ListSlotsAsync(runId, new AgentSlotQuery { After = all.Slots[4].ExecutionId }))!.Slots);
        await Assert.ThrowsAsync<ArgumentException>(async () => await host.Monitor.ListSlotsAsync(runId, new AgentSlotQuery { After = Guid.NewGuid() }));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(async () => await host.Monitor.ListSlotsAsync(runId, new AgentSlotQuery { Limit = 0 }));
    }

    [Fact]
    public async Task APageIsNoLongerThanTheStoresMonitorPage()
    {
        var host = new AgentTestHost(gates: ViewRuns, bounds: new StoreBounds { MaxMonitorPageSize = 2 });
        var runId = await host.Agents.StartAsync<CounterAgent, CountState>(new CountState(1, 3));
        await host.DrainAsync();

        var page = (await host.Monitor.ListSlotsAsync(runId, new AgentSlotQuery { Limit = 100 }))!;

        Assert.Equal(2, page.Slots.Count);
        Assert.Equal(page.Slots[1].ExecutionId, page.Next);
    }

    [Fact]
    public async Task EachSlot_ShowsWhenItWasQueuedAndStarted_AsItsJobsHistoryRecords_AlsoWhenThePageIsTheStoresLargest()
    {
        var host = new AgentTestHost(gates: ViewRuns, bounds: new StoreBounds { MaxMonitorPageSize = 2 });
        var queued = await host.Agents.StartAsync<CounterAgent, CountState>(new CountState(1, 3));
        var waiting = Assert.Single((await host.Monitor.ListSlotsAsync(queued))!.Slots);
        Assert.Equal((AgentSlotStatus.Queued, (DateTimeOffset?)null), (waiting.Status, waiting.StartedAt));
        Assert.NotNull(waiting.QueuedAt);
        await host.DrainAsync();

        var slots = (await host.Monitor.ListSlotsAsync(queued))!.Slots;

        Assert.Equal(2, slots.Count);
        foreach (var slot in slots)
        {
            var history = await host.Harness.Store.GetJobHistoryAsync(slot.ExecutionId);
            Assert.Equal(
                ((DateTimeOffset?)history[0].Timestamp, (DateTimeOffset?)history.First(t => t.State == JobState.Leased).Timestamp),
                (slot.QueuedAt, slot.StartedAt));
        }
    }

    [Fact]
    public async Task ASlotWhoseParentHasNotEnded_IsNotListedYet_AndHasNoStates()
    {
        var host = new AgentTestHost(gates: ViewEverything);
        var runId = await host.Agents.StartAsync<CounterAgent, CountState>(new CountState(1, 3));
        var root = await host.RunAttemptWithoutOutcomeAsync("w1");
        var successor = Assert.Single(await host.SlotsAsync(runId), s => s.JobId != root.Job.JobId).JobId;

        var slot = Assert.Single((await host.Monitor.ListSlotsAsync(runId))!.Slots);

        Assert.Equal((root.Job.JobId, AgentSlotStatus.Running, 1, (AgentSlotDecision?)null), (slot.ExecutionId, slot.Status, slot.Attempts, slot.Decision));
        var states = (await host.Monitor.GetSlotStatesAsync(runId, root.Job.JobId))!;
        Assert.Equal(new CountState(1, 3), states.Input!.Value.Deserialize(SegmentTestJson.Default.CountState));
        Assert.Null(states.Output);
        Assert.Equal(new AgentSlotStates(null, null), await host.Monitor.GetSlotStatesAsync(runId, successor));
    }

    [Fact]
    public async Task TheList_EndsBeforeTheFirstSlotNothingDecidesYet_SoAReadAfterItsLastSlotNeverSkipsOne()
    {
        var host = new AgentTestHost(gates: ViewRuns);
        var runId = await host.Agents.StartAsync<CounterAgent, CountState>(new CountState(1, 3));
        var root = await host.RunAttemptWithoutOutcomeAsync("w1");
        var read = (await RunSegments.ReadSegmentAsync(host.Harness.Store, runId, CancellationToken.None))!;
        var undecided = Assert.Single(read.Slots, s => s.Job.JobId != root.Job.JobId);
        var later = read.Slots[0] with { Job = read.Slots[0].Job with { JobId = Guid.NewGuid(), Sequence = undecided.Job.Sequence + 1 } };

        var listed = AgentSlots.List(runId, [.. read.Slots, later], read.Seed, nameof(CounterAgent.Count));

        Assert.Equal([root.Job.JobId], listed.Select(slot => slot.ExecutionId));
        foreach (var after in new[] { root.Job.JobId, undecided.Job.JobId })
        {
            var page = (await host.Monitor.ListSlotsAsync(runId, new AgentSlotQuery { After = after }))!;
            Assert.Equal((0, (Guid?)null), (page.Slots.Count, page.Next));
        }
    }

    [Theory]
    [InlineData("fan-out")]
    [InlineData("approval")]
    [InlineData("quarantine")]
    [InlineData("rolled-over")]
    [InlineData("rerun")]
    [InlineData("mid-commit")]
    public async Task ARunRead_IsTheRunGetRunAsyncShows_WithTheSlotsListSlotsAsyncListsInEveryKeptSegment(string scenario)
    {
        var (host, runId) = await StartAsync(scenario);
        var run = (await host.Agents.GetRunAsync(runId))!;
        var listed = new List<AgentSlotView>();
        foreach (var segment in run.Segments)
        {
            listed.AddRange(await ReadAllAsync(host, runId, segment, limit: 2));
        }

        var read = await ProjectedAsync(host.Monitor, runId);

        Assert.Equal(JsonValueKind.Undefined, read.Run.State.ValueKind);
        Assert.Equal(Json(run), Json(read.Run with { State = await host.Monitor.ReadRunStateAsync(read, CancellationToken.None) }));
        Assert.Equal(Json(listed.Select(s => s with { QueuedAt = null, StartedAt = null })), Json(read.Slots));
        Assert.Equal(Json(listed), Json(await host.Monitor.WithTimingAsync(read.Slots, CancellationToken.None)));
        Assert.NotEmpty(read.Slots);
        Assert.All(listed, s => Assert.NotNull(s.QueuedAt));
    }

    [Theory]
    [InlineData("fan-out")]
    [InlineData("approval")]
    [InlineData("quarantine")]
    [InlineData("rolled-over")]
    [InlineData("rerun")]
    [InlineData("mid-commit")]
    public async Task TheBudgetsStatesAndExplanationOfARunRead_AreWhatTheReadsByIdReturn_FromOnlyTheBudgetAndStateReads(string scenario)
    {
        var (host, runId) = await StartAsync(scenario);
        var calls = new List<string>();
        var spied = new BackWaveMonitor(StoreSpy.Wrap(host.Harness.Store, calls.Add)).Agents(host.Services);
        var read = await ProjectedAsync(host.Monitor, runId);

        Assert.Equal(
            await OutcomeAsync(() => host.Monitor.GetRunBudgetsAsync(runId).AsTask()),
            await OutcomeAsync(() => spied.ReadRunBudgetsAsync(read, CancellationToken.None).AsTask()));
        foreach (var slot in read.Slots)
        {
            Assert.Equal(
                await OutcomeAsync(() => host.Monitor.GetSlotStatesAsync(runId, slot.ExecutionId).AsTask()),
                await OutcomeAsync(() => spied.ReadSlotStatesAsync(read, slot.ExecutionId, CancellationToken.None).AsTask()));
        }
        Assert.Equal(
            await OutcomeAsync(() => host.Operator.ExplainAsync(runId).AsTask()),
            await OutcomeAsync(() => host.Operator.ExplainAsync(read, CancellationToken.None).AsTask()));
        Assert.All(calls, call => Assert.Contains(call, new[] { nameof(IBudgetStore.GetBudgetsAsync), nameof(IStateBlobStore.GetStateBlobAsync) }));

        static async Task<string> OutcomeAsync<T>(Func<Task<T>> read)
        {
            try
            {
                return Json(await read());
            }
            catch (InvalidOperationException e)
            {
                return e.GetType().Name;
            }
        }
    }

    [Fact]
    public async Task TheTimingOfMoreSlotsThanTheStoresMonitorPage_IsReadOnePageAtATime()
    {
        var host = new AgentTestHost(gates: ViewRuns, bounds: new StoreBounds { MaxMonitorPageSize = 2 });
        var runId = await host.Agents.StartAsync<CounterAgent, CountState>(new CountState(1, 5));
        await host.DrainAsync();
        var slots = (await ProjectedAsync(host.Monitor, runId)).Slots;
        Assert.Equal(5, slots.Count);
        await Assert.ThrowsAsync<ArgumentException>(async () => await host.Harness.Store.GetJobHistoriesAsync([.. slots.Select(s => s.ExecutionId)]));

        var timed = await host.Monitor.WithTimingAsync(slots, CancellationToken.None);

        Assert.Equal(Json(await ReadAllAsync(host, runId, limit: 2)), Json(timed));
        foreach (var slot in timed)
        {
            var history = await host.Harness.Store.GetJobHistoryAsync(slot.ExecutionId);
            Assert.Equal(
                ((DateTimeOffset?)history[0].Timestamp, (DateTimeOffset?)history.First(t => t.State == JobState.Leased).Timestamp),
                (slot.QueuedAt, slot.StartedAt));
        }
    }

    [Fact]
    public async Task TheHistoriesOfMoreSlotsThanTheStoresMonitorPage_AreReadOnePageAtATime_EachInFull()
    {
        var host = new AgentTestHost(gates: ViewRuns, bounds: new StoreBounds { MaxMonitorPageSize = 2 });
        var runId = await host.Agents.StartAsync<CounterAgent, CountState>(new CountState(1, 5));
        await host.DrainAsync();
        var ids = (await ProjectedAsync(host.Monitor, runId)).Slots.Select(s => s.ExecutionId).ToList();

        var histories = await host.Monitor.HistoriesAsync([.. ids, ids[0]], CancellationToken.None);

        Assert.Equal(ids.Order(), histories.Keys.Order());
        foreach (var id in ids)
        {
            Assert.Equal(Json(await host.Harness.Store.GetJobHistoryAsync(id)), Json(histories[id]));
        }
    }

    [Fact]
    public async Task ARunRead_ReadsEachKeptSegmentOnce_AndWhatGetRunAsyncReadsButTheStateBlob_WhichTheStateReadReadsAlone()
    {
        var host = new AgentTestHost(gates: ViewEverything, agentOptions: For<CounterAgent>(o => o.Limits(l => l.NodesPerSegment = 1)));
        var runId = await host.Agents.StartAsync<CounterAgent, CountState>(new CountState(1, 3));
        await host.DrainAsync();
        var (getRun, readRun) = (new List<string>(), new List<string>());
        var client = new BackWaveClient(StoreSpy.Wrap(host.Harness.Store, getRun.Add), host.Registry, host.Harness.Client.Clock).Agents(host.Services);
        var monitor = new BackWaveMonitor(StoreSpy.Wrap(host.Harness.Store, readRun.Add)).Agents(host.Services);

        await client.GetRunAsync(runId);
        var read = await ProjectedAsync(monitor, runId);

        var withoutState = Counts(getRun);
        withoutState[nameof(IStateBlobStore.GetStateBlobAsync)]--;
        Assert.Equal(withoutState, Counts(readRun));
        Assert.Equal(3, read.Run.Segments.Count);
        Assert.Equal(3, Counts(readRun)[nameof(IJobStore.GetWorkflowAsync)]);
        Assert.False(Counts(readRun).ContainsKey(nameof(IJobStore.GetJobOutputAsync)));
        Assert.Equal(
            read.Slots.Where(s => s.Status == AgentSlotStatus.Committed).Select(s => s.Segment).Distinct().Count(),
            Counts(readRun)[nameof(IJobOutputBatchStore.GetJobOutputsAsync)]);
        readRun.Clear();
        await monitor.ReadRunStateAsync(read, CancellationToken.None);
        Assert.Equal([nameof(IStateBlobStore.GetStateBlobAsync)], readRun);

        static Dictionary<string, int> Counts(List<string> calls) => calls.GroupBy(c => c).ToDictionary(g => g.Key, g => g.Count());
    }

    [Fact]
    public async Task ARunRead_ReadsTheOutputsOfASegmentsCommittedSlots_OneStoreMonitorPageAtATime()
    {
        var host = new AgentTestHost(gates: ViewRuns, bounds: new StoreBounds { MaxMonitorPageSize = 2 });
        var runId = await host.Agents.StartAsync<CounterAgent, CountState>(new CountState(1, 7));
        await host.DrainAsync();
        var committed = (await host.Harness.Store.GetWorkflowAsync(runId))!.Members
            .Count(m => m.WireName == AgentSlot.WireName && m.State == JobState.Succeeded);
        var (getRun, readRun, perSlot) = (new List<string>(), new List<string>(), new List<string>());
        var client = new BackWaveClient(StoreSpy.Wrap(host.Harness.Store, getRun.Add), host.Registry, host.Harness.Client.Clock).Agents(host.Services);
        var monitor = new BackWaveMonitor(StoreSpy.Wrap(host.Harness.Store, readRun.Add)).Agents(host.Services);
        var perSlotMonitor = new BackWaveMonitor(
            StoreSpy.Wrap<IAgentStoreSurfaceWithoutOutputBatch>(host.Harness.Store, perSlot.Add)).Agents(host.Services);

        var run = (await client.GetRunAsync(runId))!;
        var read = await ProjectedAsync(monitor, runId);
        var readPerSlot = await ProjectedAsync(perSlotMonitor, runId);

        Assert.Equal([runId], read.Run.Segments);
        Assert.True(committed >= 5, $"The run committed {committed} slots; the test needs at least three pages of two.");
        foreach (var calls in new[] { getRun, readRun })
        {
            Assert.Equal(0, calls.Count(c => c == nameof(IJobStore.GetJobOutputAsync)));
            Assert.Equal((committed + 1) / 2, calls.Count(c => c == nameof(IJobOutputBatchStore.GetJobOutputsAsync)));
        }
        Assert.Equal(committed, perSlot.Count(c => c == nameof(IJobStore.GetJobOutputAsync)));
        Assert.Equal(Json(run), Json(read.Run with { State = run.State }));
        Assert.Equal(Json(run), Json(readPerSlot.Run with { State = run.State }));
        Assert.Equal(Json(readPerSlot.Slots), Json(read.Slots));
    }

    private static async Task<(AgentTestHost Host, Guid RunId)> StartAsync(string scenario)
    {
        switch (scenario)
        {
            case "fan-out":
            {
                var host = new AgentTestHost(maxAttempts: 2, gates: ViewEverything);
                var runId = await host.Agents.StartAsync<SurveyAgent, SurveyState>(new SurveyState("", []));
                await host.DrainAsync();
                return (host, runId);
            }
            case "approval":
            {
                var host = new AgentTestHost(gates: ViewEverything, governance: Approvals);
                var runId = await host.Agents.StartAsync<RefundAgent, RefundState>(new RefundState("order-7", 500m));
                await host.DrainAsync();
                Assert.Equal(AgentWaitReason.Approval, (await host.Agents.GetRunAsync(runId))!.Wait!.Reason);
                return (host, runId);
            }
            case "quarantine":
            {
                var host = new AgentTestHost(gates: ViewEverything);
                var runId = await host.Agents.StartAsync<CounterAgent, CountState>(new CountState(1, 3));
                var root = await host.RunAttemptWithoutOutcomeAsync("w1");
                await host.Harness.Store.ReportOutcomeAsync(root.Job.JobId, root.WorkerId, root.Job.Attempt, new JobOutcome.Success(), host.Harness.Now, output: root.Output);
                await host.Operator.ApplyControlAsync(Control(ControlVerb.Quarantine, AgentControlScope.Run(runId)));
                await host.DrainAsync();
                Assert.Equal(AgentWaitReason.Quarantined, (await host.Agents.GetRunAsync(runId))!.Wait!.Reason);
                return (host, runId);
            }
            case "rolled-over":
            {
                var host = new AgentTestHost(gates: ViewEverything, agentOptions: For<CounterAgent>(o => o.Limits(l => l.NodesPerSegment = 1)));
                var runId = await host.Agents.StartAsync<CounterAgent, CountState>(new CountState(1, 3));
                await host.DrainAsync();
                Assert.Equal(3, (await host.Agents.GetRunAsync(runId))!.Segments.Count);
                return (host, runId);
            }
            case "rerun":
            {
                var host = new AgentTestHost(gates: ViewEverything);
                host.Gate.HonorTheToken();
                var runId = await host.Agents.StartAsync<RerunAgent, RerunState>(new RerunState(0));
                var root = Assert.Single(await host.SlotsAsync(runId)).JobId;
                await host.Harness.RunDueAsync();
                await host.Operator.RerunAsync(root, "alice", "stuck");
                await host.DrainAsync();
                return (host, runId);
            }
            case "mid-commit":
            {
                var host = new AgentTestHost(gates: ViewEverything);
                var runId = await host.Agents.StartAsync<CounterAgent, CountState>(new CountState(1, 3));
                await host.RunAttemptWithoutOutcomeAsync("w1");
                Assert.Equal(2, (await host.SlotsAsync(runId)).Count);
                return (host, runId);
            }
            default:
                throw new ArgumentOutOfRangeException(nameof(scenario), scenario, null);
        }
    }

    private static async Task<AgentRunRead.Projected> ProjectedAsync(AgentMonitor monitor, Guid runId)
        => Assert.IsType<AgentRunRead.Projected>(await monitor.ReadRunAsync(runId, CancellationToken.None));

    private static string Json<T>(T value) => JsonSerializer.Serialize(value, new JsonSerializerOptions(JsonSerializerDefaults.Web));

    [Fact]
    public async Task TheStatesOfANodesSlot_AreTheStateTheNodeReceived_AndTheStateItReturned()
    {
        var host = new AgentTestHost(gates: ViewEverything);
        var runId = await host.Agents.StartAsync<CounterAgent, CountState>(new CountState(1, 3));
        var other = await host.Agents.StartAsync<CounterAgent, CountState>(new CountState(7, 7));
        await host.DrainAsync();

        var states = new List<(CountState?, CountState?)>();
        foreach (var slot in (await host.Monitor.ListSlotsAsync(runId))!.Slots)
        {
            var read = (await host.Monitor.GetSlotStatesAsync(runId, slot.ExecutionId))!;
            states.Add((read.Input?.Deserialize(SegmentTestJson.Default.CountState), read.Output?.Deserialize(SegmentTestJson.Default.CountState)));
        }

        Assert.Equal([(new CountState(1, 3), new CountState(2, 3)), (new CountState(2, 3), new CountState(3, 3)), (new CountState(3, 3), new CountState(3, 3))], states);
        var otherSlot = Assert.Single((await host.Monitor.ListSlotsAsync(other))!.Slots).ExecutionId;
        Assert.Null(await host.Monitor.GetSlotStatesAsync(runId, otherSlot));
        Assert.NotNull(await host.Monitor.GetSlotStatesAsync(other, otherSlot));
    }

    [Fact]
    public async Task ThePassThroughSlotsOfAFanOut_HaveNoStates()
    {
        var host = new AgentTestHost(maxAttempts: 2, gates: ViewEverything);
        var runId = await host.Agents.StartAsync<SurveyAgent, SurveyState>(new SurveyState("", []));
        await host.DrainAsync();

        var fork = (await host.Monitor.ListSlotsAsync(runId))!.Slots.Single(s => s.Kind == AgentSlotKind.PassThrough);

        Assert.Equal(new AgentSlotStates(null, null), await host.Monitor.GetSlotStatesAsync(runId, fork.ExecutionId));
    }

    [Fact]
    public async Task TheBudgetsOfARun_AreEveryBudgetItsSpendDrawsOn_ByUnitThenScope_WithWhatEachReservedAndConsumed()
    {
        var host = new AgentTestHost(
            gates: ViewRuns,
            governance: Spending(g => g
                .Budget(AgentBudgetScope.Global, Cents, BudgetMode.Soft, 100_000)
                .Budget(AgentBudgetScope.EachValueOf("tenant"), Cents, BudgetMode.Hard, 30_000)
                .Budget(AgentBudgetScope.Attribute("tenant", "globex"), Cents, BudgetMode.Hard, 1_000)
                .Budget(AgentBudgetScope.Definition("refunder"), Cents, BudgetMode.Hard, 50_000)),
            agentOptions: For<RefundAgent>(o => o.Budget("tokens", BudgetMode.Soft, 900).Budget(Cents, BudgetMode.Hard, 10_000)));
        var runId = await host.Agents.StartAsync<RefundAgent, RefundState>(new RefundState("order-7", 40m), Tenant("acme"));
        IReadOnlyList<AgentBudgetView>? whileDispatching = null;
        host.Ledger.AfterRefund = () => whileDispatching = host.Monitor.GetRunBudgetsAsync(runId).AsTask().GetAwaiter().GetResult();
        await host.DrainAsync();

        var budgets = (await host.Monitor.GetRunBudgetsAsync(runId))!;

        (AgentBudgetScope, string, BudgetMode, long?)[] terms =
        [
            (AgentBudgetScope.Run(runId), Cents, BudgetMode.Hard, 10_000),
            (AgentBudgetScope.Definition("refunder"), Cents, BudgetMode.Hard, 50_000),
            (AgentBudgetScope.Attribute("tenant", "acme"), Cents, BudgetMode.Hard, 30_000),
            (AgentBudgetScope.Global, Cents, BudgetMode.Soft, 100_000),
            (AgentBudgetScope.Run(runId), "tokens", BudgetMode.Soft, 900),
        ];
        Assert.Equal(terms, budgets.Select(b => (b.Scope, b.Unit, b.Mode, b.Limit)));
        Assert.Equal([(4_000L, 0L), (4_000, 0), (4_000, 0), (4_000, 0), (0, 0)], budgets.Select(b => (b.Consumed, b.Reserved)));
        Assert.Equal(terms, whileDispatching!.Select(b => (b.Scope, b.Unit, b.Mode, b.Limit)));
        Assert.Equal([(0L, 4_000L), (0, 4_000), (0, 4_000), (0, 4_000), (0, 0)], whileDispatching!.Select(b => (b.Consumed, b.Reserved)));
    }

    [Fact]
    public async Task TheBudgetsOfAChildRun_AreItsOwn_ThenThoseOfTheRunsAboveIt_NearestFirst()
    {
        var host = new AgentTestHost(
            gates: ViewRuns, governance: Spending(),
            agentOptions: (type, options) =>
            {
                if (type == typeof(GuardianAgent))
                {
                    options.Budget(Cents, BudgetMode.Hard, 9_000);
                }
                if (type == typeof(WardAgent))
                {
                    options.Budget(Cents, BudgetMode.Soft, 8_000);
                }
            });
        var guardian = await host.Agents.StartAsync<GuardianAgent, GuardianState>(new GuardianState("refund", Depth: 1));
        await host.DrainAsync();
        var below = new Dictionary<Guid, int>();
        foreach (var ward in await host.Harness.Store.FindRunsAsync("$ancestor", guardian.ToString("D"), null, 10))
        {
            below[ward] = (await host.Harness.Store.FindRunsAsync("$ancestor", ward.ToString("D"), null, 10)).Count;
        }
        var (middle, leaf) = (below.Single(w => w.Value == 1).Key, below.Single(w => w.Value == 0).Key);

        var budgets = (await host.Monitor.GetRunBudgetsAsync(leaf))!;

        Assert.Equal(
            [
                (AgentBudgetScope.Run(leaf), BudgetMode.Soft, (long?)8_000, 4_000L),
                (AgentBudgetScope.Run(middle), BudgetMode.Soft, 8_000, 8_000),
                (AgentBudgetScope.Run(guardian), BudgetMode.Hard, 9_000, 8_000),
            ],
            budgets.Select(b => (b.Scope, b.Mode, b.Limit, b.Consumed)));
    }

    [Fact]
    public async Task TheBudgetsOfARunThatSpentNothing_AreEmpty_AndOfAnUnknownRun_Null()
    {
        var host = new AgentTestHost(gates: ViewRuns, governance: Spending(g => g.Budget(AgentBudgetScope.Global, Cents, BudgetMode.Hard, 1_000)));
        var runId = await host.Agents.StartAsync<CounterAgent, CountState>(new CountState(1, 2));
        await host.DrainAsync();

        Assert.Empty((await host.Monitor.GetRunBudgetsAsync(runId))!);
        Assert.Null(await host.Monitor.GetRunBudgetsAsync(Guid.NewGuid()));
    }

    [Fact]
    public async Task TheDefinitionOfAnAgent_IsItsVersionNodesCapabilitiesAndLimits_AsThisHostRegistersIt()
    {
        var host = new AgentTestHost(
            gates: ViewRuns,
            agentOptions: For<RefundAgent>(o => o.Limits(l =>
            {
                l.MaxNodeExecutions = 40;
                l.MaxDuration = TimeSpan.FromHours(2);
                l.NodesPerSegment = 50;
            })));

        var refunder = (await host.Monitor.GetDefinitionAsync("refunder"))!;
        var research = (await host.Monitor.GetDefinitionAsync("research"))!;
        var ward = (await host.Monitor.GetDefinitionAsync("ward"))!;

        Assert.Equal(
            ("refunder", 1, "Propose", (int?)40, (TimeSpan?)TimeSpan.FromHours(2), 50),
            (refunder.Name, refunder.Version, refunder.StartNode, refunder.MaxNodeExecutions, refunder.MaxDuration, refunder.NodesPerSegment));
        Assert.Equal(["Propose", "Report"], refunder.Nodes);
        Assert.Equal(["payments.refund"], refunder.Capabilities);
        Assert.Equal(
            ("research", 2, "Plan", (int?)null, (TimeSpan?)null, 1_000),
            (research.Name, research.Version, research.StartNode, research.MaxNodeExecutions, research.MaxDuration, research.NodesPerSegment));
        Assert.Equal(["Evaluate", "Plan", "Research"], research.Nodes);
        Assert.Empty(research.Capabilities);
        Assert.Equal(["mail.send", "payments.refund"], ward.Capabilities);
        Assert.Null(await host.Monitor.GetDefinitionAsync("nobody"));
    }

    [Fact]
    public async Task EveryRead_IsDenied_WhileItsGateIsNotSet_EvenWithEveryOperatorGateOpen()
    {
        foreach (var host in new[] { new AgentTestHost(), new AgentTestHost(gates: AgentTestHost.AllowEverything) })
        {
            var runId = await host.Agents.StartAsync<CounterAgent, CountState>(new CountState(1, 2));
            await host.DrainAsync();
            var slot = (await host.SlotsAsync(runId))[0].JobId;
            var monitor = host.Monitor;

            await DeniedAsync(() => monitor.GetDefinitionAsync("counter").AsTask(), nameof(AgentControlGates.AuthorizeViewRuns));
            await DeniedAsync(() => monitor.GetRunBudgetsAsync(runId).AsTask(), nameof(AgentControlGates.AuthorizeViewRuns));
            await DeniedAsync(() => monitor.ListSlotsAsync(runId).AsTask(), nameof(AgentControlGates.AuthorizeViewRuns));
            await DeniedAsync(() => monitor.ReadRunAsync(runId, CancellationToken.None).AsTask(), nameof(AgentControlGates.AuthorizeViewRuns));
            await DeniedAsync(() => monitor.GetSlotStatesAsync(runId, slot).AsTask(), nameof(AgentControlGates.AuthorizeViewRunState));
            await DeniedAsync(() => monitor.GetDefinitionAsync("nobody").AsTask(), nameof(AgentControlGates.AuthorizeViewRuns));
            await DeniedAsync(() => monitor.ListSlotsAsync(Guid.NewGuid()).AsTask(), nameof(AgentControlGates.AuthorizeViewRuns));
            await DeniedAsync(() => monitor.ReadRunAsync(Guid.NewGuid(), CancellationToken.None).AsTask(), nameof(AgentControlGates.AuthorizeViewRuns));
            await DeniedAsync(() => monitor.GetSlotStatesAsync(Guid.NewGuid(), Guid.NewGuid()).AsTask(), nameof(AgentControlGates.AuthorizeViewRunState));
        }
    }

    [Fact]
    public async Task TheRunsGate_DoesNotOpenTheStates_NorTheStatesGateTheRuns()
    {
        var runs = new AgentTestHost(gates: ViewRuns);
        var states = new AgentTestHost(gates: g => g.AuthorizeViewRunState = (_, _) => ValueTask.FromResult(true));
        foreach (var host in new[] { runs, states })
        {
            var runId = await host.Agents.StartAsync<CounterAgent, CountState>(new CountState(1, 2));
            await host.DrainAsync();
            var slot = (await host.SlotsAsync(runId))[0].JobId;

            if (host == runs)
            {
                Assert.NotNull(await host.Monitor.GetDefinitionAsync("counter"));
                Assert.NotNull(await host.Monitor.GetRunBudgetsAsync(runId));
                Assert.NotNull(await host.Monitor.ListSlotsAsync(runId));
                await DeniedAsync(() => host.Monitor.GetSlotStatesAsync(runId, slot).AsTask(), nameof(AgentControlGates.AuthorizeViewRunState));
            }
            else
            {
                Assert.NotNull(await host.Monitor.GetSlotStatesAsync(runId, slot));
                await DeniedAsync(() => host.Monitor.ListSlotsAsync(runId).AsTask(), nameof(AgentControlGates.AuthorizeViewRuns));
            }
        }
    }

    [Fact]
    public async Task EachGate_ReceivesTheReadItDecides_SoAGateCanLimitAReaderToSomeRuns()
    {
        var asked = new List<AgentOperatorRequest>();
        var host = new AgentTestHost(gates: g => g.AuthorizeViewRuns = g.AuthorizeViewRunState = (request, _) =>
        {
            asked.Add(request);
            return ValueTask.FromResult(true);
        });
        var runId = await host.Agents.StartAsync<CounterAgent, CountState>(new CountState(1, 2));
        await host.DrainAsync();
        var slots = await host.SlotsAsync(runId);
        var slot = slots[0].JobId;

        await host.Monitor.GetDefinitionAsync("counter");
        await host.Monitor.GetRunBudgetsAsync(runId);
        await host.Monitor.ListSlotsAsync(runId);
        var read = await ProjectedAsync(host.Monitor, runId);
        await host.Monitor.ReadRunStateAsync(read, CancellationToken.None);
        await host.Monitor.GetSlotStatesAsync(runId, slot);

        Assert.Equal(
            [
                new AgentOperatorRequest.ViewDefinition("counter"),
                new AgentOperatorRequest.ViewBudgets(runId),
                new AgentOperatorRequest.ViewSlots(runId),
                new AgentOperatorRequest.ViewSlots(runId),
                new AgentOperatorRequest.ViewSlotStates(runId, slots[^1].JobId),
                new AgentOperatorRequest.ViewSlotStates(runId, slot),
            ],
            asked);
    }

    [Fact]
    public async Task TheRunStateRead_AsksTheStateGateAboutTheSlotWhoseOutputSetTheState_NotTheLastBranchThatRan()
    {
        var asked = new List<AgentOperatorRequest>();
        var host = new AgentTestHost(maxAttempts: 2, gates: gates =>
        {
            ViewEverything(gates);
            gates.AuthorizeViewRunState = (request, _) =>
            {
                asked.Add(request);
                return ValueTask.FromResult(true);
            };
        });
        var runId = await host.Agents.StartAsync<SurveyAgent, SurveyState>(new SurveyState("", []));
        await host.Harness.RunDueAsync();
        var run = (await host.Agents.GetRunAsync(runId))!;
        Assert.Equal([("Plan", null), ("Search", "web"), ("Search", "docs")], run.History.Select(h => (h.Node, h.Branch)));
        var read = await ProjectedAsync(host.Monitor, runId);

        var state = await host.Monitor.ReadRunStateAsync(read, CancellationToken.None);

        Assert.Equal([new AgentOperatorRequest.ViewSlotStates(runId, run.History[0].ExecutionId)], asked);
        Assert.Equal(Json(run.State), Json(state));
    }

    [Fact]
    public async Task AReadOfAnIdNoRunHas_ReturnsNull()
    {
        var host = new AgentTestHost(gates: ViewEverything);
        var runId = await host.Agents.StartAsync<CounterAgent, CountState>(new CountState(1, 2));
        await host.DrainAsync();
        var slot = (await host.SlotsAsync(runId))[0].JobId;

        Assert.Null(await host.Monitor.ListSlotsAsync(Guid.NewGuid()));
        Assert.Null(await host.Monitor.ReadRunAsync(Guid.NewGuid(), CancellationToken.None));
        Assert.Null(await host.Monitor.GetRunBudgetsAsync(Guid.NewGuid()));
        Assert.Null(await host.Monitor.GetSlotStatesAsync(runId, Guid.NewGuid()));
        Assert.Null(await host.Monitor.GetSlotStatesAsync(Guid.NewGuid(), slot));
    }

    [Fact]
    public async Task ARunRead_OfARunWhoseAgentThisHostDoesNotRegister_NamesTheAgentAndTheRunsAttributes_AndProjectsNothing()
    {
        var host = new AgentTestHost(gates: ViewRuns);
        var tenant = ScopeAttributes.From([new("tenant", "acme")]);
        var runId = await host.Agents.StartAsync<CounterAgent, CountState>(new CountState(1, 2), new AgentStartOptions { Attributes = tenant });
        await host.DrainAsync();
        var other = new ServiceCollection().UseAgents(agents => ViewRuns(agents.Controls)).BuildServiceProvider();

        var read = await new BackWaveMonitor(host.Harness.Store).Agents(other).ReadRunAsync(runId, CancellationToken.None);

        var unregistered = Assert.IsType<AgentRunRead.Unregistered>(read);
        Assert.Equal((runId, "counter", "acme"), (unregistered.RunId, unregistered.Agent, unregistered.Attributes["tenant"]));
    }
}
