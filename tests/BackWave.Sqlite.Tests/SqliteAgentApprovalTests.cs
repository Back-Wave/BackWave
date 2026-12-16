using BackWave.Pro;
using BackWave.Pro.Agents;
using BackWave.Storage;

namespace BackWave.Sqlite.Tests;

public sealed class SqliteAgentApprovalTests
{
    [Fact]
    public async Task AnEffectThatNeedsAnApproval_WaitsForIt_AndTheApprovalDispatchesItOnce_WithItsAuditRecords()
    {
        await using var host = SqliteAgentHost.Start();
        var runId = await host.Agents.StartAsync<SqliteRefundAgent, RefundTicket>(new RefundTicket("ORD-A", 120m));
        await host.AdvanceAsync(TimeSpan.FromSeconds(5));
        var waiting = (await host.Agents.GetRunAsync(runId))!;
        Assert.Equal((AgentRunStatus.Waiting, AgentWaitReason.Approval), (waiting.Status, waiting.Wait?.Reason));
        var approval = waiting.Wait!.Approval!;
        Assert.Equal(("payments.refund", "ORD-A"), (approval.Effect, approval.Parameters.GetProperty("orderId").GetString()));
        Assert.Equal([GovernanceDecision.RequireApproval], (await DecisionsAsync(host, runId)).Select(d => d.Decision!.Value));
        Assert.Empty(host.Refunds.Keys);

        Assert.Equal(AgentApprovalResult.Posted, await host.Agents.ApproveAsync(runId, approval.ActionHash, "bob"));
        await host.AdvanceAsync(TimeSpan.FromSeconds(10));

        var run = (await host.Agents.GetRunAsync(runId))!;
        Assert.Equal((AgentRunStatus.Completed, "refunded"), (run.Status, run.State.GetProperty("Outcome").GetString()));
        Assert.Equal([approval.ActionId.ToString("D")], host.Refunds.Keys);
        var decisions = await DecisionsAsync(host, runId);
        Assert.Equal([GovernanceDecision.RequireApproval, GovernanceDecision.Allow], decisions.Select(d => d.Decision!.Value));
        Assert.All(decisions, d => Assert.Equal((approval.ActionId, approval.ActionHash), (d.ActionId!.Value, d.ActionHash!)));
        Assert.NotNull(decisions[1].ApprovalId);
        var records = await host.Operator.ListGovernanceRecordsAsync(new AgentGovernanceQuery { RunId = runId });
        var outcome = Assert.Single(records, r => r.Record.Kind == GovernanceRecordKind.Outcome).Record;
        Assert.Equal(approval.ActionId, outcome.ActionId);
        Assert.Single(records, r => r.Record.Kind == GovernanceRecordKind.RunStarted);

        Assert.Equal(AgentApprovalResult.AlreadyPresent, await host.Agents.ApproveAsync(runId, approval.ActionHash, "bob"));
        await host.AdvanceAsync(TimeSpan.FromSeconds(10));
        Assert.Equal([approval.ActionId.ToString("D")], host.Refunds.Keys);
    }

    private static async Task<IReadOnlyList<GovernanceRecord>> DecisionsAsync(SqliteAgentHost host, Guid runId)
        => [.. (await host.Operator.ListGovernanceRecordsAsync(new AgentGovernanceQuery { RunId = runId, Kind = GovernanceRecordKind.EffectDecision }))
            .Select(r => r.Record)];
}
