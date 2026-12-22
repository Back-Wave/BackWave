using BackWave.Pro;
using BackWave.Pro.Agents;
using BackWave.Storage;

namespace BackWave.Tests.Agents;

/// <summary>
/// A run whose committed route names a node that a deploy renamed: each test parks a run of <see cref="ShiftAgent"/>,
/// renames a node in its map as a deploy would, and lets the run go on.
/// </summary>
public sealed class AgentUnknownNodeTests
{
    public AgentUnknownNodeTests() => ShiftAgent.Deploy();

    private static AgentControlRequest Control(ControlVerb verb, AgentControlScope scope)
        => new() { Verb = verb, Scope = scope, Actor = "alice", Reason = "incident" };

    private static string Refusal(string node)
        => $"Its next position '{node}' is not in agent 'shift' (version 1). The agent has: {string.Join(", ", ShiftAgent.Nodes.Keys)}. "
           + $"Add [AgentNode(MovedFrom = [\"{node}\"])] to the node that replaces it.";

    /// <summary>Runs the one due slot of the run as a worker would, and commits its outcome.</summary>
    private static async Task StepAsync(AgentTestHost host)
    {
        var attempt = await host.RunAttemptWithoutOutcomeAsync("step-worker");
        Assert.Equal(OutcomeResult.Applied, await host.Harness.Store.ReportOutcomeAsync(
            attempt.Job.JobId, attempt.WorkerId, attempt.Job.Attempt, new JobOutcome.Success(), host.Harness.Now, output: attempt.Output));
    }

    /// <summary>Asserts the run failed with the refusal of <paramref name="node"/>, and that every slot ran once and succeeded.</summary>
    private static async Task AssertRefusedAsync(AgentTestHost host, Guid runId, string node)
    {
        Assert.All(await host.SlotsAsync(runId), slot => Assert.Equal((JobState.Succeeded, 1), (slot.State, slot.Attempt)));
        var run = (await host.Agents.GetRunAsync(runId))!;
        Assert.Equal((AgentRunStatus.Failed, Refusal(node)), (run.Status, run.FailureReason));
    }

    [Fact]
    public async Task ARunParkedAtAWait_WhoseNodeADeployRenamed_FailsWhenItsSignalComes_WithoutARetry()
    {
        var host = new AgentTestHost(maxAttempts: 3);
        var runId = await host.Agents.StartAsync<ShiftAgent, ShiftState>(new ShiftState("wait"));
        await host.DrainAsync();
        Assert.Equal(AgentWaitReason.Signal, (await host.Agents.GetRunAsync(runId))!.Wait?.Reason);

        ShiftAgent.Rename("Review", "Approve");
        Assert.Equal(AgentSignalResult.Posted, await host.Agents.SignalAsync(runId, new Approve(true, "bob"), "approve-1"));
        await host.DrainAsync();

        await AssertRefusedAsync(host, runId, "Review");
        Assert.Equal(["Start", "Review"], ShiftAgent.Ran);
    }

    [Fact]
    public async Task ARunParkedAtADelay_WhoseNextNodeADeployRenamed_FailsWhenTheDelayEnds_WithoutARetry()
    {
        var host = new AgentTestHost(maxAttempts: 3);
        var runId = await host.Agents.StartAsync<ShiftAgent, ShiftState>(new ShiftState("delay"));
        await host.DrainAsync();
        Assert.Equal(AgentWaitReason.Delay, (await host.Agents.GetRunAsync(runId))!.Wait?.Reason);

        ShiftAgent.Rename("Review", "Approve");
        await host.Harness.AdvanceAsync(ShiftAgent.Nap + TimeSpan.FromHours(1));

        await AssertRefusedAsync(host, runId, "Review");
        Assert.Equal(["Start"], ShiftAgent.Ran);
    }

    [Fact]
    public async Task ARunParkedAtAnApproval_WhoseNextNodeADeployRenamed_FailsWhenTheApprovalComes_AndDispatchesNothing()
    {
        var host = new AgentTestHost(maxAttempts: 3, governance: governance => governance
            .Effect<IssueRefund, RefundReceipt, RefundHandler>()
            .Policy<IssueRefund>("refund-limit", r => r.Approver is null ? PolicyDecision.RequireApproval("every refund needs an approval") : PolicyDecision.Allow));
        var runId = await host.Agents.StartAsync<ShiftAgent, ShiftState>(new ShiftState("approval"));
        await host.DrainAsync();
        var approval = (await host.Agents.GetRunAsync(runId))!.Wait?.Approval;
        Assert.NotNull(approval);

        ShiftAgent.Rename("Review", "Approve");
        Assert.Equal(AgentApprovalResult.Posted, await host.Agents.ApproveAsync(runId, approval.ActionHash, "bob"));
        await host.DrainAsync();

        await AssertRefusedAsync(host, runId, "Review");
        Assert.Empty(host.Ledger.Calls);
        Assert.Equal(["Start"], ShiftAgent.Ran);
    }

    [Fact]
    public async Task AChildStart_WhoseNextNodeADeployRenamed_StartsNoChild_AndFailsTheRun()
    {
        var host = new AgentTestHost(maxAttempts: 3);
        var runId = await host.Agents.StartAsync<ShiftAgent, ShiftState>(new ShiftState("child"));
        await StepAsync(host);

        ShiftAgent.Rename("Review", "Approve");
        await host.DrainAsync();

        await AssertRefusedAsync(host, runId, "Review");
        Assert.Empty(host.Log.Runs);
        Assert.Equal(["Start"], ShiftAgent.Ran);
    }

    [Fact]
    public async Task AFanOut_WhoseBranchNodeADeployRenamed_StartsNoBranch_AndFailsTheRun()
    {
        var host = new AgentTestHost(maxAttempts: 3);
        var runId = await host.Agents.StartAsync<ShiftAgent, ShiftState>(new ShiftState("fork"));
        await StepAsync(host);

        ShiftAgent.Rename("Search", "Find");
        await host.DrainAsync();

        await AssertRefusedAsync(host, runId, "Search");
        Assert.Equal(2, (await host.SlotsAsync(runId)).Count);
        Assert.Equal(["Start"], ShiftAgent.Ran);
    }

    [Fact]
    public async Task ABranch_WhoseNodeADeployRenamedAfterTheForkStartedIt_FailsThatBranchOnce_AndTheJoinRuns()
    {
        var host = new AgentTestHost(maxAttempts: 3);
        var runId = await host.Agents.StartAsync<ShiftAgent, ShiftState>(new ShiftState("fork"));
        await StepAsync(host);
        await StepAsync(host);
        Assert.Equal(5, (await host.SlotsAsync(runId)).Count);

        ShiftAgent.Rename("Search", "Find");
        await host.DrainAsync();

        Assert.All(await host.SlotsAsync(runId), slot => Assert.Equal((JobState.Succeeded, 1), (slot.State, slot.Attempt)));
        var run = (await host.Agents.GetRunAsync(runId))!;
        Assert.Equal((AgentRunStatus.Completed, "reviewed"), (run.Status, run.State.GetProperty("Outcome").GetString()));
        Assert.Equal(["Start", "Review"], ShiftAgent.Ran);
        Assert.Equal([("docs", Refusal("Search")), ("web", Refusal("Search"))], ShiftAgent.Joined);
    }

    [Fact]
    public async Task ACancelledRun_ParkedAtANodeADeployRenamed_EndsCancelled()
    {
        var host = new AgentTestHost(maxAttempts: 3, gates: AgentTestHost.AllowEverything);
        var runId = await host.Agents.StartAsync<ShiftAgent, ShiftState>(new ShiftState("delay"));
        await host.DrainAsync();

        ShiftAgent.Rename("Review", "Approve");
        await host.Operator.ApplyControlAsync(Control(ControlVerb.Cancel, AgentControlScope.Run(runId)));
        await host.Harness.AdvanceAsync(ShiftAgent.Nap + TimeSpan.FromHours(1));

        Assert.Equal(AgentRunStatus.Cancelled, (await host.Agents.GetRunAsync(runId))!.Status);
        Assert.Equal(["Start"], ShiftAgent.Ran);
    }
}

public sealed record ShiftState(string Scenario, string? Outcome = null);

/// <summary>
/// A hand-built agent whose node map a test changes between slots, as a deploy changes the code a parked run
/// goes on with. Its Start node parks the run by its scenario: at a wait in Review, at a delay before Review, at
/// an approval before Review, at a child start before Review, or at a fan-out to Search that joins at Review.
/// Only <see cref="AgentUnknownNodeTests"/> starts it, one test at a time.
/// </summary>
public sealed class ShiftAgent : IAgent<ShiftState>
{
    public static readonly TimeSpan Nap = TimeSpan.FromDays(1);

    private static readonly List<string> RanNodes = [];

    private static readonly List<(string Branch, string Reason)> FailedBranches = [];

    public static Dictionary<string, AgentNode<ShiftState>> Nodes { get; } = new(StringComparer.Ordinal);

    public static AgentDefinition Definition { get; } = Define();

    /// <summary>The nodes that ran since the last <see cref="Deploy"/>, in order.</summary>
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

    /// <summary>The branches that a join saw fail since the last <see cref="Deploy"/>, by name, with their reasons.</summary>
    public static IReadOnlyList<(string Branch, string Reason)> Joined
    {
        get
        {
            lock (RanNodes)
            {
                return [.. FailedBranches.OrderBy(b => b.Branch, StringComparer.Ordinal)];
            }
        }
    }

    /// <summary>Puts back the first version's nodes, and forgets which ran.</summary>
    public static void Deploy()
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

    /// <summary>Renames node <paramref name="from"/> to <paramref name="to"/>, as a deploy of a new version does.</summary>
    public static void Rename(string from, string to)
    {
        Nodes[to] = Nodes[from];
        Nodes.Remove(from);
    }

    private static AgentDefinition Define()
    {
        Deploy();
        return new AgentDefinition<ShiftState>("shift", 1, "Start", Nodes, ["payments.refund"]);
    }

    private static NodeResult<ShiftState> Start(ShiftState state)
    {
        var review = new NodeResult<ShiftState>.Continue("Review", state);
        return state.Scenario switch
        {
            "wait" => review,
            "delay" => new NodeResult<ShiftState>.Delay(Nap, review),
            "approval" => NodeResult<ShiftState>.Effect.Propose(new IssueRefund("order-7", 500m), review),
            "child" => NodeResult<ShiftState>.StartChild.Of<WardAgent, WardState>(new WardState("complete"), review),
            "fork" => new NodeResult<ShiftState>.FanOut(
                [("docs", new NodeResult<ShiftState>.Continue("Search", state)), ("web", new NodeResult<ShiftState>.Continue("Search", state))], review),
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
        return context.Signal<Approve>() is null && state.Scenario == "wait"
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
