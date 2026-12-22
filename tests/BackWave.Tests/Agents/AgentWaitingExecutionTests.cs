using BackWave.Pro.Agents;
using BackWave.Storage;

namespace BackWave.Tests.Agents;

public sealed class AgentWaitingExecutionTests
{
    private static GovernanceBuilder Approvals(GovernanceBuilder governance) => governance
        .Effect<IssueRefund, RefundReceipt, RefundHandler>()
        .Policy<IssueRefund>(
            "refund-limit",
            r => r.Effect.Amount <= 100m || r.Approver is not null
                ? PolicyDecision.Allow
                : PolicyDecision.RequireApproval($"a refund of {r.Effect.Amount} is over 100"));

    private static AgentControlRequest Cancel(Guid executionId)
        => new() { Verb = ControlVerb.Cancel, Scope = AgentControlScope.Execution(executionId), Actor = "alice", Reason = "incident" };

    private static async Task<AgentRun> RunAsync(AgentTestHost host, Guid runId) => (await host.Agents.GetRunAsync(runId))!;

    [Fact]
    public async Task ARunThatWaitsForAnApproval_NamesTheExecutionThatWaits_AndACancelOfItEndsTheRunUnsent()
    {
        var host = new AgentTestHost(gates: AgentTestHost.AllowEverything, governance: g => Approvals(g));
        var runId = await host.Agents.StartAsync<RefundAgent, RefundState>(new RefundState("order-7", 500m));
        await host.DrainAsync();

        var waiting = await RunAsync(host, runId);
        Assert.Equal((AgentRunStatus.Waiting, AgentWaitReason.Approval), (waiting.Status, waiting.Wait?.Reason));
        var executionId = Assert.NotNull(waiting.Wait!.ExecutionId);
        Assert.DoesNotContain(executionId, waiting.History.Select(h => h.ExecutionId));

        await host.Operator.ApplyControlAsync(Cancel(executionId));
        await host.DrainAsync();

        Assert.Equal(AgentRunStatus.Cancelled, (await RunAsync(host, runId)).Status);
        Assert.Empty(host.Ledger.Calls);
    }

    [Fact]
    public async Task APendingApproval_ListsTheCapabilitiesItsEffectRequires()
    {
        var host = new AgentTestHost(governance: g => Approvals(g));
        var runId = await host.Agents.StartAsync<RefundAgent, RefundState>(new RefundState("order-7", 500m));
        await host.DrainAsync();

        Assert.Equal(["payments.refund"], (await RunAsync(host, runId)).Wait!.Approval!.RequiredCapabilities);
    }

    [Fact]
    public async Task ARunThatWaitsForASignal_NamesTheExecutionThatWaits_AsPendingListsIt()
    {
        var host = new AgentTestHost(gates: AgentTestHost.AllowEverything);
        var runId = await host.Agents.StartAsync<ApproverAgent, ApprovalState>(new ApprovalState("deploy", null));
        await host.DrainAsync();

        var waiting = await RunAsync(host, runId);
        Assert.Equal(AgentWaitReason.Signal, waiting.Wait?.Reason);
        Assert.Equal(Assert.Single(waiting.Pending).ExecutionId, waiting.Wait!.ExecutionId);

        await host.Operator.ApplyControlAsync(Cancel(waiting.Wait.ExecutionId!.Value));
        await host.DrainAsync();

        Assert.Equal(AgentRunStatus.Cancelled, (await RunAsync(host, runId)).Status);
    }

    public static TheoryData<WaitPath, ControlVerb> PathsAndVerbs()
    {
        var rows = new TheoryData<WaitPath, ControlVerb>();
        foreach (var path in Enum.GetValues<WaitPath>())
        {
            foreach (var verb in new[] { ControlVerb.Cancel, ControlVerb.Disable, ControlVerb.Drain, ControlVerb.Quarantine, ControlVerb.Revoke })
            {
                rows.Add(path, verb);
            }
        }
        return rows;
    }

    public static TheoryData<WaitPath, ControlVerb> PathsPastANodeAndVerbs()
    {
        var rows = new TheoryData<WaitPath, ControlVerb>();
        foreach (var path in Enum.GetValues<WaitPath>().Where(p => p.ToString().StartsWith("Signal", StringComparison.Ordinal)))
        {
            rows.Add(path, ControlVerb.Cancel);
            rows.Add(path, ControlVerb.Revoke);
        }
        rows.Add(WaitPath.ChildWokenByADrainWhilePausedThenHeld, ControlVerb.Revoke);
        return rows;
    }

    [Theory]
    [MemberData(nameof(PathsAndVerbs))]
    public async Task TheExecutionAWaitNamed_TakesEveryControl_ForAsLongAsTheWaitLasts(WaitPath path, ControlVerb verb)
    {
        var (host, runId, named) = await WaitAlongAsync(path);

        await host.Operator.ApplyControlAsync(new AgentControlRequest
        {
            Verb = verb, Scope = AgentControlScope.Execution(named), Actor = "alice", Reason = "incident",
        });
        await host.DrainAsync();

        var run = await RunAsync(host, runId);
        switch (verb)
        {
            case ControlVerb.Cancel:
                Assert.Equal(AgentRunStatus.Cancelled, run.Status);
                break;
            case ControlVerb.Disable:
                Assert.Equal((AgentRunStatus.Waiting, AgentWaitReason.Paused), (run.Status, run.Wait?.Reason));
                break;
            case ControlVerb.Drain:
                Assert.Equal(AgentRunStatus.Drained, run.Status);
                break;
            case ControlVerb.Quarantine:
                Assert.Equal((AgentRunStatus.Waiting, AgentWaitReason.Quarantined), (run.Status, run.Wait?.Reason));
                break;
            case ControlVerb.Revoke:
                Assert.Equal([AgentControlRules.Every], (await host.Operator.ExplainAsync(runId))!.Revoked);
                break;
        }
        Assert.Empty(host.Ledger.Calls);
    }

    [Theory]
    [MemberData(nameof(PathsPastANodeAndVerbs))]
    public async Task TheNodeThatStartedTheWait_TakesNoCancelOrRevoke_OnceTheWaitHeld(WaitPath path, ControlVerb verb)
    {
        var (host, runId, _) = await WaitAlongAsync(path);
        var waitingFor = (await RunAsync(host, runId)).Wait;
        var started = (await RunAsync(host, runId)).History[^1].ExecutionId;

        await host.Operator.ApplyControlAsync(new AgentControlRequest
        {
            Verb = verb, Scope = AgentControlScope.Execution(started), Actor = "alice", Reason = "incident",
        });
        await host.DrainAsync();

        var decision = (await host.Operator.ExplainAsync(runId))!;
        Assert.Equal((AgentControlMode.Proceed, 0), (decision.Mode, decision.Revoked.Count));
        var run = await RunAsync(host, runId);
        Assert.Equal((AgentRunStatus.Waiting, waitingFor), (run.Status, run.Wait));
    }

    /// <summary>
    /// Starts a run that waits along <paramref name="path"/>: it reads the execution the wait names at its start,
    /// then drives the wait until a later slot waits in the same wait.
    /// </summary>
    private static async Task<(AgentTestHost Host, Guid RunId, Guid Named)> WaitAlongAsync(WaitPath path)
    {
        var senders = new Senders();
        var host = new AgentTestHost(
            gates: AgentTestHost.AllowEverything,
            checkSignal: senders.CheckAsync,
            governance: path == WaitPath.ApprovalWokenByADrainWhilePausedThenHeld ? (Action<GovernanceBuilder>)(g => Approvals(g)) : null,
            agentOptions: path == WaitPath.SignalPausedThenHeldInALaterSegment ? (Action<Type, AgentOptions>)((_, o) => o.Limits(l => l.NodesPerSegment = 1)) : null);
        var runId = path switch
        {
            WaitPath.ChildWokenByADrainWhilePausedThenHeld => await host.Agents.StartAsync<GuardianAgent, GuardianState>(new GuardianState("wait")),
            WaitPath.ApprovalWokenByADrainWhilePausedThenHeld => await host.Agents.StartAsync<RefundAgent, RefundState>(new RefundState("order-7", 500m)),
            _ => await host.Agents.StartAsync<RerunAgent, RerunState>(new RerunState(0, Wait: true)),
        };
        await host.DrainAsync();
        var named = (await RunAsync(host, runId)).Wait!.ExecutionId!.Value;
        var reason = (await RunAsync(host, runId)).Wait!.Reason;

        switch (path)
        {
            case WaitPath.SignalHeldForTwoDeniedSignals:
                await PostAsync(host, senders, runId, "m1");
                await host.DrainAsync();
                await PostAsync(host, senders, runId, "m2");
                await host.DrainAsync();
                break;
            case WaitPath.SignalPausedAtTheWakeThenHeld or WaitPath.SignalPausedThenHeldInALaterSegment:
                var disable = await ApplyAsync(host, ControlVerb.Disable, runId);
                await PostAsync(host, senders, runId, "m1");
                await host.DrainAsync();
                Assert.Equal(AgentWaitReason.Paused, (await RunAsync(host, runId)).Wait?.Reason);
                await host.Operator.EndControlAsync(disable, "alice");
                await host.DrainAsync();
                break;
            case WaitPath.SignalPausedTwiceThenHeld:
                var first = await ApplyAsync(host, ControlVerb.Disable, runId);
                var second = await ApplyAsync(host, ControlVerb.Quarantine, runId);
                await PostAsync(host, senders, runId, "m1");
                await host.DrainAsync();
                await host.Operator.EndControlAsync(second, "alice");
                await host.DrainAsync();
                Assert.Equal(AgentWaitReason.Paused, (await RunAsync(host, runId)).Wait?.Reason);
                await host.Operator.EndControlAsync(first, "alice");
                await host.DrainAsync();
                break;
            case WaitPath.SignalPausedDuringTheSenderCheckThenHeld:
                Guid? during = null;
                senders.OnFirstCheck = async () => during = await ApplyAsync(host, ControlVerb.Disable, runId);
                await PostAsync(host, senders, runId, "m1");
                await host.DrainAsync();
                Assert.Equal(AgentWaitReason.Paused, (await RunAsync(host, runId)).Wait?.Reason);
                await host.Operator.EndControlAsync(during!.Value, "alice");
                await host.DrainAsync();
                break;
            default:
                var held = await ApplyAsync(host, ControlVerb.Disable, runId);
                var drain = await ApplyAsync(host, ControlVerb.Drain, runId);
                await host.DrainAsync();
                Assert.Equal(AgentWaitReason.Paused, (await RunAsync(host, runId)).Wait?.Reason);
                await host.Operator.EndControlAsync(drain, "alice");
                await host.Operator.EndControlAsync(held, "alice");
                await host.DrainAsync();
                break;
        }

        var waiting = await RunAsync(host, runId);
        Assert.Equal((AgentRunStatus.Waiting, reason), (waiting.Status, waiting.Wait?.Reason));
        Assert.NotEqual(named, waiting.Wait!.ExecutionId);
        return (host, runId, named);
    }

    private static async Task PostAsync(AgentTestHost host, Senders senders, Guid runId, string dedupe)
    {
        senders.Posting = true;
        Assert.Equal(AgentSignalResult.Posted, await host.Agents.SignalAsync(runId, new Approve(true, "mallory"), dedupe, sender: "mallory"));
        senders.Posting = false;
    }

    private static async Task<Guid> ApplyAsync(AgentTestHost host, ControlVerb verb, Guid runId)
        => (await host.Operator.ApplyControlAsync(new AgentControlRequest
        {
            Verb = verb, Scope = AgentControlScope.Run(runId), Actor = "alice", Reason = "incident",
        })).ControlId;

    /// <summary>
    /// A sender check that lets mallory post, then denies her at the waiting slot, and runs a hook in its first
    /// check there.
    /// </summary>
    private sealed class Senders
    {
        public bool Posting { get; set; }

        public Func<Task>? OnFirstCheck { get; set; }

        public async ValueTask<bool> CheckAsync(AgentSignalRequest request, CancellationToken cancellationToken)
        {
            if (Posting)
            {
                return true;
            }
            if (OnFirstCheck is { } hook)
            {
                OnFirstCheck = null;
                await hook();
            }
            return request.Sender == "alice";
        }
    }

    [Theory]
    [InlineData(ControlVerb.Cancel)]
    [InlineData(ControlVerb.Revoke)]
    public async Task ASecondWaitOnTheSameKey_TakesNoCancelOrRevokeOnTheFirstWaitsExecution_AndItsOwnExecutionCancelsIt(ControlVerb verb)
    {
        var host = new AgentTestHost(gates: AgentTestHost.AllowEverything);
        var runId = await host.Agents.StartAsync<RerunAgent, RerunState>(new RerunState(0, Wait: true));
        await host.DrainAsync();
        var first = (await RunAsync(host, runId)).Wait!.ExecutionId!.Value;
        Assert.Equal(AgentSignalResult.Posted, await host.Agents.SignalAsync(runId, new Approve(true, "alice"), "s1", sender: "alice"));
        await host.DrainAsync();
        var waiting = await RunAsync(host, runId);
        Assert.Equal((AgentRunStatus.Waiting, AgentWaitReason.Signal, first), (waiting.Status, waiting.Wait?.Reason, waiting.History[^1].ExecutionId));
        var second = waiting.Wait!.ExecutionId!.Value;

        await host.Operator.ApplyControlAsync(new AgentControlRequest
        {
            Verb = verb, Scope = AgentControlScope.Execution(first), Actor = "alice", Reason = "incident",
        });
        await host.DrainAsync();

        var decision = (await host.Operator.ExplainAsync(runId))!;
        Assert.Equal((AgentControlMode.Proceed, 0), (decision.Mode, decision.Revoked.Count));
        Assert.Equal((AgentRunStatus.Waiting, waiting.Wait), ((await RunAsync(host, runId)).Status, (await RunAsync(host, runId)).Wait));

        await host.Operator.ApplyControlAsync(Cancel(second));
        await host.DrainAsync();

        Assert.Equal(AgentRunStatus.Cancelled, (await RunAsync(host, runId)).Status);
    }

    [Theory]
    [InlineData(ControlVerb.Cancel)]
    [InlineData(ControlVerb.Revoke)]
    public async Task ADelayPausedBeforeItsRelease_TakesNoCancelOrRevokeOnTheNodeThatStartedIt_AndItsPendingExecutionCancelsIt(ControlVerb verb)
    {
        var host = new AgentTestHost(gates: AgentTestHost.AllowEverything);
        host.Gate.IgnoreTheToken();
        var runId = await host.Agents.StartAsync<RerunAgent, RerunState>(new RerunState(0, Delay: true));
        await host.Harness.RunDueAsync();
        var disable = await ApplyAsync(host, ControlVerb.Disable, runId);
        host.Gate.Release.SetResult();
        for (var tries = 0; (await RunAsync(host, runId)).Wait?.Reason != AgentWaitReason.Paused; tries++)
        {
            Assert.True(tries < 500, "The run never paused before the delay's release.");
            await host.Harness.RunDueAsync();
            await Task.Delay(10);
        }
        await host.Operator.EndControlAsync(disable, "alice");
        await host.Harness.RunDueAsync();
        var delayed = await RunAsync(host, runId);
        Assert.Equal((AgentRunStatus.Waiting, AgentWaitReason.Delay, "Work"), (delayed.Status, delayed.Wait?.Reason, delayed.History[^1].Node));

        await host.Operator.ApplyControlAsync(new AgentControlRequest
        {
            Verb = verb, Scope = AgentControlScope.Execution(delayed.History[^1].ExecutionId), Actor = "alice", Reason = "incident",
        });
        await host.Harness.RunDueAsync();

        var decision = (await host.Operator.ExplainAsync(runId))!;
        Assert.Equal((AgentControlMode.Proceed, 0), (decision.Mode, decision.Revoked.Count));
        Assert.Equal((AgentRunStatus.Waiting, delayed.Wait), ((await RunAsync(host, runId)).Status, (await RunAsync(host, runId)).Wait));

        await host.Operator.ApplyControlAsync(Cancel(Assert.Single(delayed.Pending).ExecutionId));
        await host.Harness.RunDueAsync();

        Assert.Equal(AgentRunStatus.Cancelled, (await RunAsync(host, runId)).Status);
    }

    [Fact]
    public async Task ARunThatWaitsForAChild_NamesTheExecutionThatWaits_AsPendingListsIt()
    {
        var host = new AgentTestHost();
        var guardian = await host.Agents.StartAsync<GuardianAgent, GuardianState>(new GuardianState("wait"));
        await host.DrainAsync();

        var waiting = await RunAsync(host, guardian);
        Assert.Equal(AgentWaitReason.Child, waiting.Wait?.Reason);
        Assert.Equal(Assert.Single(waiting.Pending).ExecutionId, waiting.Wait!.ExecutionId);
    }
}

/// <summary>How a slot that carries a wait hands the wait on to the slot after it, before a client applies a control.</summary>
public enum WaitPath
{
    SignalHeldForTwoDeniedSignals,
    SignalPausedAtTheWakeThenHeld,
    SignalPausedTwiceThenHeld,
    SignalPausedDuringTheSenderCheckThenHeld,
    SignalPausedThenHeldInALaterSegment,
    SignalWokenByADrainWhilePausedThenHeld,
    ChildWokenByADrainWhilePausedThenHeld,
    ApprovalWokenByADrainWhilePausedThenHeld,
}
