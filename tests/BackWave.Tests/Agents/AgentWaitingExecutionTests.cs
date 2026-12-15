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
