using BackWave.Operations;
using BackWave.Pro;
using BackWave.Pro.Agents;
using BackWave.Storage;

namespace BackWave.Oracle.Tests;

/// <summary>
/// A run on Oracle that waits for an approval: a Disable or a Quarantine of its tenant still shows the approval and
/// the execution that waits for it, and a workflow cancel by id leaves the run waiting.
/// </summary>
[Collection("oracle")]
public sealed class OracleAgentApprovalTests
{
    private static AgentStartOptions Globex => new() { Attributes = ScopeAttributes.Empty.With("tenant", "globex") };

    [Theory]
    [InlineData(ControlVerb.Disable, AgentWaitReason.Paused)]
    [InlineData(ControlVerb.Quarantine, AgentWaitReason.Quarantined)]
    public async Task ARunHeldWhileItWaitsForAnApproval_StillShowsTheApproval_AndTheApprovalDispatchesOnceAfterTheHoldEnds(
        ControlVerb verb, AgentWaitReason reason)
    {
        var host = await OracleAgentHost.StartAsync();
        var runId = await host.Agents.StartAsync<OracleRefundAgent, RefundTicket>(new RefundTicket("ORD-B", 120m), Globex);
        await host.AdvanceAsync(TimeSpan.FromSeconds(1));
        var waiting = (await host.Agents.GetRunAsync(runId))!.Wait!;
        Assert.Equal(AgentWaitReason.Approval, waiting.Reason);

        var hold = await host.Operator.ApplyControlAsync(new AgentControlRequest
        {
            Verb = verb, Scope = AgentControlScope.Attribute("tenant", "globex"), Actor = "alice", Reason = "incident",
        });
        await host.AdvanceAsync(TimeSpan.FromSeconds(10));

        var held = (await host.Agents.GetRunAsync(runId))!.Wait!;
        Assert.Equal(
            (reason, waiting.ExecutionId, waiting.Approval!.ActionId, waiting.Approval.ActionHash),
            (held.Reason, held.ExecutionId, held.Approval?.ActionId, held.Approval?.ActionHash));
        Assert.Equal(AgentApprovalResult.Posted, await host.Agents.ApproveAsync(runId, held.Approval!.ActionHash, "bob"));
        await host.AdvanceAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(0, host.Refunds.Count);

        await host.Operator.EndControlAsync(hold.ControlId, "alice");
        await host.AdvanceAsync(TimeSpan.FromSeconds(10));

        var run = (await host.Agents.GetRunAsync(runId))!;
        Assert.Equal((AgentRunStatus.Completed, "refunded"), (run.Status, run.State.GetProperty("Outcome").GetString()));
        Assert.Equal(1, host.Refunds.Count);
    }

    [Fact]
    public async Task AWorkflowCancelOfARunThatWaitsForAnApproval_LeavesTheRunWaitingForIt()
    {
        var host = await OracleAgentHost.StartAsync();
        var runId = await host.Agents.StartAsync<OracleRefundAgent, RefundTicket>(new RefundTicket("ORD-C", 130m), Globex);
        await host.AdvanceAsync(TimeSpan.FromSeconds(1));
        var approval = (await host.Agents.GetRunAsync(runId))!.Wait!.Approval!;

        var result = await new BackWaveOperator(host.Store, host).CancelWorkflowAsync(runId, "mallory");

        Assert.Equal((true, 0, 0), (result.Found, result.CancelledImmediately, result.CancellationRequested));
        Assert.Contains(nameof(AgentOperator), result.Refusal);
        var run = (await host.Agents.GetRunAsync(runId))!;
        Assert.Equal((AgentRunStatus.Waiting, AgentWaitReason.Approval, approval.ActionHash), (run.Status, run.Wait!.Reason, run.Wait.Approval?.ActionHash));
    }

    [Fact]
    public async Task AJobCancelOrRescheduleOfTheExecutionThatWaitsForAnApproval_LeavesTheRunWaitingForIt()
    {
        var host = await OracleAgentHost.StartAsync();
        var runId = await host.Agents.StartAsync<OracleRefundAgent, RefundTicket>(new RefundTicket("ORD-D", 140m), Globex);
        await host.AdvanceAsync(TimeSpan.FromSeconds(1));
        var waiting = (await host.Agents.GetRunAsync(runId))!.Wait!;
        var @operator = new BackWaveOperator(host.Store, host);

        Assert.Equal(CancelResult.Refused, await @operator.CancelJobAsync(waiting.ExecutionId!.Value, "mallory"));
        Assert.Equal(RescheduleResult.Refused, await @operator.RescheduleAsync(waiting.ExecutionId.Value, host.GetUtcNow(), "mallory"));
        await host.AdvanceAsync(TimeSpan.FromSeconds(10));

        var run = (await host.Agents.GetRunAsync(runId))!;
        Assert.Equal(
            (AgentRunStatus.Waiting, AgentWaitReason.Approval, waiting.Approval!.ActionHash),
            (run.Status, run.Wait?.Reason, run.Wait?.Approval?.ActionHash));
        Assert.Empty(await host.Store.ListAuditRecordsAsync(waiting.ExecutionId.Value.ToString()));
        Assert.Equal(0, host.Refunds.Count);
    }
}

public sealed record RefundTicket(string OrderId, decimal Amount, string? Outcome = null);

public sealed record OracleRefundReceipt(string RefundId);

[Effect("oracle.refund", Requires = ["payments.refund"])]
public sealed partial record OracleRefund(string OrderId, decimal Amount) : IEffect<OracleRefundReceipt>;

/// <summary>The refunds the handler did.</summary>
public sealed class RefundLedger
{
    private int _count;

    public int Count => Volatile.Read(ref _count);

    public void Refunded() => Interlocked.Increment(ref _count);
}

public sealed class OracleRefundHandler(RefundLedger ledger) : IEffectHandler<OracleRefund, OracleRefundReceipt>
{
    public ValueTask<OracleRefundReceipt> DispatchAsync(OracleRefund effect, EffectContext context, CancellationToken cancellationToken)
    {
        ledger.Refunded();
        return ValueTask.FromResult(new OracleRefundReceipt(context.IdempotencyKey));
    }
}

/// <summary>Proposes a refund that needs an approval, then records how it ended.</summary>
[Agent("oracle-refunder", Requires = ["payments.refund"])]
public partial class OracleRefundAgent
{
    [AgentNode(Start = true)]
    public NodeResult<RefundTicket> Propose(RefundTicket state)
        => Effect(state, new OracleRefund(state.OrderId, state.Amount), then: Next.Report);

    [AgentNode]
    public NodeResult<RefundTicket> Report(RefundTicket state, AgentContext context)
        => Complete(state with { Outcome = context.Outcome<OracleRefundReceipt>() is EffectOutcome<OracleRefundReceipt>.Succeeded ? "refunded" : "not refunded" });
}
