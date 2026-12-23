using System.Text.Json;
using BackWave.Pro;
using BackWave.Pro.Agents;
using BackWave.Storage;

namespace BackWave.Tests.Agents;

/// <summary>
/// A run whose committed route names a node that a deploy renamed and did not raise the version for: each test parks
/// a run of <see cref="ShiftAgent"/>, renames a node in its map as such a deploy would, and lets the run go on. At the
/// same version, a host cannot tell whether older or newer code committed the route, so the slot retries, and its
/// last attempt fails the run with the fix.
/// </summary>
public sealed class AgentUnknownNodeTests
{
    private const int MaxAttempts = 3;

    public AgentUnknownNodeTests() => ShiftAgent.Reset();

    private static void ViewRuns(AgentControlGates gates) => gates.AuthorizeViewRuns = (_, _) => ValueTask.FromResult(true);

    private static AgentControlRequest Control(ControlVerb verb, AgentControlScope scope)
        => new() { Verb = verb, Scope = scope, Actor = "alice", Reason = "incident" };

    private static string Refusal(string node, string nodes)
        => $"Its next position '{node}' is not in agent 'shift' (version 1), and the step has used its {MaxAttempts} attempts. "
            + $"The agent has: {nodes}. "
            + $"If a deploy added '{node}', raise [Agent(Version)] in that deploy. "
            + $"If a deploy renamed or removed it, add [AgentNode(MovedFrom = [\"{node}\"])] to the node that replaces it. "
            + $"In an AgentDefinition built by hand, raise its version, or map '{node}' to that node in its moved parameter.";

    private static async Task StepAsync(AgentTestHost host)
    {
        var attempt = await host.RunAttemptWithoutOutcomeAsync("step-worker");
        Assert.Equal(OutcomeResult.Applied, await host.Harness.Store.ReportOutcomeAsync(
            attempt.Job.JobId, attempt.WorkerId, attempt.Job.Attempt, new JobOutcome.Success(), host.Harness.Now, output: attempt.Output));
    }

    private static async Task AssertRefusedAsync(AgentTestHost host, Guid runId, string node, string nodes)
    {
        var slots = await host.SlotsAsync(runId);
        Assert.All(slots, slot => Assert.Equal(JobState.Succeeded, slot.State));
        Assert.Equal(MaxAttempts, Assert.Single(slots, slot => slot.Attempt > 1).Attempt);
        var run = (await host.Agents.GetRunAsync(runId))!;
        Assert.Equal((AgentRunStatus.Failed, Refusal(node, nodes)), (run.Status, run.FailureReason));
        var refused = (await host.Monitor.ListSlotsAsync(runId))!.Slots[^1];
        Assert.Equal(new AgentSlotDecision.Refuse(node, Refusal(node, nodes)), refused.Decision);
        Assert.DoesNotContain(run.History, e => e.ExecutionId == refused.ExecutionId);
        Assert.Equal(run.History.Count, run.Totals.NodeExecutions);
    }

    [Fact]
    public async Task ARunParkedAtAWait_WhoseNodeADeployRenamed_RetriesWhenItsSignalComes_AndFailsWithTheFixOnTheLastAttempt()
    {
        var host = new AgentTestHost(maxAttempts: MaxAttempts, gates: ViewRuns);
        var runId = await host.Agents.StartAsync<ShiftAgent, ShiftState>(new ShiftState(ShiftScenario.Wait));
        await host.DrainAsync();
        Assert.Equal(AgentWaitReason.Signal, (await host.Agents.GetRunAsync(runId))!.Wait?.Reason);

        ShiftAgent.Rename("Review", "Approve");
        Assert.Equal(AgentSignalResult.Posted, await host.Agents.SignalAsync(runId, new Approve(true, "bob"), "approve-1"));
        await host.DrainAsync();

        await AssertRefusedAsync(host, runId, "Review", "Start, Search, Approve");
        Assert.Equal(["Start", "Review"], ShiftAgent.Ran);
    }

    [Fact]
    public async Task ARunParkedAtADelay_WhoseNextNodeADeployRenamed_RetriesWhenTheDelayEnds_AndFailsWithTheFixOnTheLastAttempt()
    {
        var host = new AgentTestHost(maxAttempts: MaxAttempts, gates: ViewRuns);
        var runId = await host.Agents.StartAsync<ShiftAgent, ShiftState>(new ShiftState(ShiftScenario.Delay));
        await host.DrainAsync();
        Assert.Equal(AgentWaitReason.Delay, (await host.Agents.GetRunAsync(runId))!.Wait?.Reason);

        ShiftAgent.Rename("Review", "Approve");
        await host.Harness.AdvanceAsync(ShiftAgent.Nap + TimeSpan.FromHours(1));

        await AssertRefusedAsync(host, runId, "Review", "Start, Search, Approve");
        Assert.Equal(["Start"], ShiftAgent.Ran);
    }

    [Fact]
    public async Task ARunParkedAtAnApproval_WhoseNextNodeADeployRenamed_DispatchesNothingOnAnyAttempt_AndFailsWithTheFix()
    {
        var host = new AgentTestHost(maxAttempts: MaxAttempts, gates: ViewRuns, governance: governance => governance
            .Effect<IssueRefund, RefundReceipt, RefundHandler>()
            .Policy<IssueRefund>("refund-limit", r => r.Approver is null ? PolicyDecision.RequireApproval("every refund needs an approval") : PolicyDecision.Allow));
        var runId = await host.Agents.StartAsync<ShiftAgent, ShiftState>(new ShiftState(ShiftScenario.Approval));
        await host.DrainAsync();
        var approval = (await host.Agents.GetRunAsync(runId))!.Wait?.Approval;
        Assert.NotNull(approval);

        ShiftAgent.Rename("Review", "Approve");
        Assert.Equal(AgentApprovalResult.Posted, await host.Agents.ApproveAsync(runId, approval.ActionHash, "bob"));
        await host.DrainAsync();

        await AssertRefusedAsync(host, runId, "Review", "Start, Search, Approve");
        Assert.Empty(host.Ledger.Calls);
        Assert.Equal(["Start"], ShiftAgent.Ran);
    }

    [Fact]
    public async Task AChildStart_WhoseNextNodeADeployRenamed_StartsNoChildOnAnyAttempt_AndFailsTheRunWithTheFix()
    {
        var host = new AgentTestHost(maxAttempts: MaxAttempts, gates: ViewRuns);
        var runId = await host.Agents.StartAsync<ShiftAgent, ShiftState>(new ShiftState(ShiftScenario.Child));
        await StepAsync(host);

        ShiftAgent.Rename("Review", "Approve");
        await host.DrainAsync();

        await AssertRefusedAsync(host, runId, "Review", "Start, Search, Approve");
        Assert.Empty(host.Log.Runs);
        Assert.Equal(["Start"], ShiftAgent.Ran);
    }

    [Fact]
    public async Task AFanOut_WhoseBranchNodeADeployRenamed_StartsNoBranchOnAnyAttempt_AndFailsTheRunWithTheFix()
    {
        var host = new AgentTestHost(maxAttempts: MaxAttempts, gates: ViewRuns);
        var runId = await host.Agents.StartAsync<ShiftAgent, ShiftState>(new ShiftState(ShiftScenario.Fork));
        await StepAsync(host);

        ShiftAgent.Rename("Search", "Find");
        await host.DrainAsync();

        await AssertRefusedAsync(host, runId, "Search", "Start, Review, Find");
        Assert.Equal(2, (await host.SlotsAsync(runId)).Count);
        Assert.Equal(["Start"], ShiftAgent.Ran);
    }

    [Fact]
    public async Task ABranch_WhoseNodeADeployRenamedAfterTheForkStartedIt_FailsThatBranchOnItsLastAttempt_AndTheJoinRuns()
    {
        var host = new AgentTestHost(maxAttempts: MaxAttempts);
        var runId = await host.Agents.StartAsync<ShiftAgent, ShiftState>(new ShiftState(ShiftScenario.Fork));
        await StepAsync(host);
        await StepAsync(host);
        Assert.Equal(5, (await host.SlotsAsync(runId)).Count);

        ShiftAgent.Rename("Search", "Find");
        await host.DrainAsync();

        var slots = await host.SlotsAsync(runId);
        Assert.All(slots, slot => Assert.Equal(JobState.Succeeded, slot.State));
        Assert.Equal(2, slots.Count(slot => slot.Attempt == MaxAttempts));
        var run = (await host.Agents.GetRunAsync(runId))!;
        Assert.Equal((AgentRunStatus.Completed, "reviewed"), (run.Status, run.State.GetProperty("Outcome").GetString()));
        Assert.Equal(["Start", "Review"], ShiftAgent.Ran);
        Assert.Equal(
            [("docs", Refusal("Search", "Start, Review, Find")), ("web", Refusal("Search", "Start, Review, Find"))],
            ShiftAgent.FailedBranchesJoined);
        Assert.Equal(["Start", "Review"], run.History.Select(e => e.Node));
        Assert.Equal(2, run.Totals.NodeExecutions);
    }

    /// <summary>
    /// A fan-out to docs, which runs Search, and web, which runs Review, joins at Review, under a MaxNodeExecutions of
    /// 3. The fork admits both branches: 1 execution before it and 2 branches make 3. A deploy renames Search, so docs
    /// is refused and runs no node. The join then runs as the third node execution, not a fourth: the refused branch
    /// spent none of the limit, and no node ran past it.
    /// </summary>
    [Fact]
    public async Task ARefusedBranch_SpendsNoNodeExecution_SoTheJoinRunsWithinMaxNodeExecutions_AndTheCountIsTheNodesThatRan()
    {
        const int max = 3;
        var host = new AgentTestHost(maxAttempts: MaxAttempts, agentOptions: (type, options) =>
        {
            if (type == typeof(ShiftAgent))
            {
                options.Limits(l => l.MaxNodeExecutions = max);
            }
        });
        var runId = await host.Agents.StartAsync<ShiftAgent, ShiftState>(new ShiftState(ShiftScenario.SplitFork));
        await StepAsync(host);
        await StepAsync(host);
        Assert.Equal(5, (await host.SlotsAsync(runId)).Count);

        ShiftAgent.Rename("Search", "Find");
        await host.DrainAsync();

        var run = (await host.Agents.GetRunAsync(runId))!;
        Assert.Equal((AgentRunStatus.Completed, null), (run.Status, run.FailureReason));
        Assert.Equal(["Start", "Review", "Review"], ShiftAgent.Ran);
        Assert.Equal([("docs", Refusal("Search", "Start, Review, Find"))], ShiftAgent.FailedBranchesJoined);
        Assert.Equal([("Start", null), ("Review", "web"), ("Review", null)], run.History.Select(e => (e.Node, e.Branch)));
        Assert.Equal(ShiftAgent.Ran.Count, run.Totals.NodeExecutions);
    }

    [Fact]
    public async Task ANodeThatFailedTheRun_StillListsAsAFailure_AfterADeployRenamedIt()
    {
        var host = new AgentTestHost(maxAttempts: MaxAttempts, gates: ViewRuns);
        ShiftAgent.Nodes["Start"] = (_, _, _) => ValueTask.FromResult<NodeResult<ShiftState>>(new NodeResult<ShiftState>.Fail("no stock"));
        var runId = await host.Agents.StartAsync<ShiftAgent, ShiftState>(new ShiftState(ShiftScenario.Wait));
        await host.DrainAsync();

        ShiftAgent.Rename("Start", "Begin");

        var failed = Assert.Single((await host.Monitor.ListSlotsAsync(runId))!.Slots);
        Assert.Equal(("Start", new AgentSlotDecision.Fail("no stock")), (failed.Node, failed.Decision));
    }

    [Fact]
    public async Task AnOrdinaryFailure_StoresNoRefusedKey_AndARefusalStoresIt()
    {
        var failing = new AgentTestHost(maxAttempts: MaxAttempts);
        ShiftAgent.Nodes["Start"] = (_, _, _) => ValueTask.FromResult<NodeResult<ShiftState>>(new NodeResult<ShiftState>.Fail("no stock"));
        var failedRun = await failing.Agents.StartAsync<ShiftAgent, ShiftState>(new ShiftState(ShiftScenario.Wait));
        await failing.DrainAsync();
        ShiftAgent.Reset();
        var refusing = new AgentTestHost(maxAttempts: MaxAttempts);
        var refusedRun = await refusing.Agents.StartAsync<ShiftAgent, ShiftState>(new ShiftState(ShiftScenario.Wait));
        await refusing.DrainAsync();
        ShiftAgent.Rename("Review", "Approve");
        Assert.Equal(AgentSignalResult.Posted, await refusing.Agents.SignalAsync(refusedRun, new Approve(true, "bob"), "approve-1"));
        await refusing.DrainAsync();

        Assert.Equal(AgentRunStatus.Failed, (await failing.Agents.GetRunAsync(failedRun))!.Status);
        Assert.Equal(AgentRunStatus.Failed, (await refusing.Agents.GetRunAsync(refusedRun))!.Status);
        Assert.False(StoredOutput(await failing.SlotsAsync(failedRun)).TryGetProperty("refused", out _));
        Assert.True(StoredOutput(await refusing.SlotsAsync(refusedRun)).GetProperty("refused").GetBoolean());

        static JsonElement StoredOutput(IReadOnlyList<JobRecord> slots) => JsonDocument.Parse(slots[^1].Output!.Value).RootElement;
    }

    [Fact]
    public async Task ACancelledRun_ParkedAtANodeADeployRenamed_EndsCancelled()
    {
        var host = new AgentTestHost(maxAttempts: MaxAttempts, gates: AgentTestHost.AllowEverything);
        var runId = await host.Agents.StartAsync<ShiftAgent, ShiftState>(new ShiftState(ShiftScenario.Delay));
        await host.DrainAsync();

        ShiftAgent.Rename("Review", "Approve");
        await host.Operator.ApplyControlAsync(Control(ControlVerb.Cancel, AgentControlScope.Run(runId)));
        await host.Harness.AdvanceAsync(ShiftAgent.Nap + TimeSpan.FromHours(1));

        Assert.Equal(AgentRunStatus.Cancelled, (await host.Agents.GetRunAsync(runId))!.Status);
        Assert.Equal(["Start"], ShiftAgent.Ran);
    }
}

public enum ShiftScenario
{
    Wait,
    Delay,
    Approval,
    Child,
    Fork,
    SplitFork,
}

public sealed record ShiftState(ShiftScenario Scenario, string? Outcome = null);

/// <summary>
/// A hand-built agent whose node map a test changes between slots, as a deploy changes the code a parked run
/// goes on with. Its Start node parks the run by its scenario: at a wait in Review, at a delay before Review, at
/// an approval before Review, at a child start before Review, or at a fan-out that joins at Review. Both branches of
/// the fan-out run Search, or, when split, docs runs Search and web runs Review.
/// Only <see cref="AgentUnknownNodeTests"/> starts it, one test at a time.
/// </summary>
public sealed class ShiftAgent : IAgent<ShiftState>
{
    public static readonly TimeSpan Nap = TimeSpan.FromDays(1);

    private static readonly List<string> RanNodes = [];

    private static readonly List<(string Branch, string Reason)> FailedBranches = [];

    public static Dictionary<string, AgentNode<ShiftState>> Nodes { get; } = new(StringComparer.Ordinal);

    public static AgentDefinition Definition { get; } = Define();

    public static IReadOnlyList<string> Ran
    {
        get
        {
            lock (RanNodes)
            {
                return [.. RanNodes];
            }
        }
    }

    public static IReadOnlyList<(string Branch, string Reason)> FailedBranchesJoined
    {
        get
        {
            lock (RanNodes)
            {
                return [.. FailedBranches.OrderBy(b => b.Branch, StringComparer.Ordinal)];
            }
        }
    }

    public static void Reset()
    {
        lock (RanNodes)
        {
            RanNodes.Clear();
            FailedBranches.Clear();
        }
        Nodes.Clear();
        Nodes["Start"] = Node("Start", Start);
        Nodes["Review"] = Node("Review", Review);
        Nodes["Search"] = Node("Search", state => new NodeResult<ShiftState>.Complete(state));
    }

    public static void Rename(string from, string to)
    {
        Nodes[to] = Nodes[from];
        Nodes.Remove(from);
    }

    private static AgentDefinition Define()
    {
        Reset();
        return new AgentDefinition<ShiftState>("shift", 1, "Start", Nodes, ["payments.refund"]);
    }

    private static NodeResult<ShiftState> Start(ShiftState state)
    {
        var review = new NodeResult<ShiftState>.Continue("Review", state);
        return state.Scenario switch
        {
            ShiftScenario.Wait => review,
            ShiftScenario.Delay => new NodeResult<ShiftState>.Delay(Nap, review),
            ShiftScenario.Approval => NodeResult<ShiftState>.Effect.Propose(new IssueRefund("order-7", 500m), review),
            ShiftScenario.Child => NodeResult<ShiftState>.StartChild.Of<WardAgent, WardState>(new WardState("complete"), review),
            ShiftScenario.Fork => new NodeResult<ShiftState>.FanOut(
                [("docs", new NodeResult<ShiftState>.Continue("Search", state)), ("web", new NodeResult<ShiftState>.Continue("Search", state))], review),
            ShiftScenario.SplitFork => new NodeResult<ShiftState>.FanOut(
                [("docs", new NodeResult<ShiftState>.Continue("Search", state)), ("web", new NodeResult<ShiftState>.Continue("Review", state))], review),
            _ => new NodeResult<ShiftState>.Fail($"unknown scenario {state.Scenario}"),
        };
    }

    private static NodeResult<ShiftState> Review(ShiftState state, AgentContext context)
    {
        lock (RanNodes)
        {
            foreach (var (branch, outcome) in context.Branches<ShiftState>() ?? new Dictionary<string, BranchOutcome<ShiftState>>())
            {
                if (outcome is BranchOutcome<ShiftState>.Failed failed)
                {
                    FailedBranches.Add((branch, failed.Reason));
                }
            }
        }
        return context.Signal<Approve>() is null && state.Scenario == ShiftScenario.Wait
            ? NodeResult<ShiftState>.Suspend.For<Approve>(state)
            : new NodeResult<ShiftState>.Complete(state with { Outcome = "reviewed" });
    }

    private static AgentNode<ShiftState> Node(string name, Func<ShiftState, NodeResult<ShiftState>> run)
        => Node(name, (state, _) => run(state));

    private static AgentNode<ShiftState> Node(string name, Func<ShiftState, AgentContext, NodeResult<ShiftState>> run)
        => (_, state, context) =>
        {
            lock (RanNodes)
            {
                RanNodes.Add(name);
            }
            return ValueTask.FromResult(run(state, context));
        };
}
