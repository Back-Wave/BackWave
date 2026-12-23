using System.Text.Json;
using System.Text.Json.Serialization;
using BackWave.Pro.Agents;
using BackWave.Storage;

namespace BackWave.Sqlite.Tests;

public sealed class SqliteAgentGraphTests
{
    private static ReviewTicket Draft => new("launch", []);

    [Fact]
    public async Task AGraphWait_ParksTheRun_TakesTheSignal_FoldsIt_AndGoesOn()
    {
        await using var host = SqliteAgentHost.Start();
        var runId = await host.Agents.StartAsync<SqliteReviewGraph, ReviewTicket>(Draft);
        await host.AdvanceAsync(TimeSpan.FromSeconds(5));

        var waiting = (await host.Agents.GetRunAsync(runId))!;
        Assert.Equal((AgentRunStatus.Waiting, AgentWaitReason.Signal, "answer"), (waiting.Status, waiting.Wait?.Reason, waiting.Wait?.WaitKey));
        Assert.Equal(AgentSignalResult.Posted, await host.Agents.SignalAsync(runId, new Answer("bob"), "answer-1", sender: "bob"));
        await host.AdvanceAsync(TimeSpan.FromSeconds(5));

        var run = (await host.Agents.GetRunAsync(runId))!;
        Assert.Equal(AgentRunStatus.Completed, run.Status);
        Assert.Equal(["sqlite-draft", "answer", "answer", "sqlite-publish"], run.History.Select(h => h.Node));
        var state = run.State.Deserialize(SqliteGraphJson.Default.ReviewTicket)!;
        Assert.Equal("bob", state.AnsweredBy);
        Assert.Equal(["draft", "answered", "publish"], state.Trail);
    }

    [Fact]
    public async Task AGraphWaitsTimeoutPath_RunsWhenNoSignalComes_AndRejoinsAfterTheWait()
    {
        await using var host = SqliteAgentHost.Start();
        var runId = await host.Agents.StartAsync<SqliteReviewGraph, ReviewTicket>(Draft);

        await host.AdvanceAsync(SqliteReviewGraph.Patience + TimeSpan.FromSeconds(5));

        var run = (await host.Agents.GetRunAsync(runId))!;
        Assert.Equal(AgentRunStatus.Completed, run.Status);
        Assert.Equal(["sqlite-draft", "answer", "answer", "sqlite-chase", "sqlite-publish"], run.History.Select(h => h.Node));
        Assert.Equal(["draft", "chase", "publish"], run.State.Deserialize(SqliteGraphJson.Default.ReviewTicket)!.Trail);
    }

    [Fact]
    public async Task ACrashAfterAGraphWaitsFold_BeforeItsSlotCommits_CommitsOneDecisionOnTheRetry()
    {
        await using var host = SqliteAgentHost.Start();
        var runId = await host.Agents.StartAsync<SqliteReviewGraph, ReviewTicket>(Draft);
        await host.AdvanceAsync(TimeSpan.FromSeconds(5));
        await host.Agents.SignalAsync(runId, new Answer("bob"), "answer-1", sender: "bob");

        var (lost, output) = await host.RunOneWithoutOutcomeAsync();
        await host.AdvanceAsync(SqliteAgentHost.Lease + TimeSpan.FromMinutes(1));

        var run = (await host.Agents.GetRunAsync(runId))!;
        Assert.Equal(AgentRunStatus.Completed, run.Status);
        Assert.Equal(["draft", "answered", "publish"], run.State.Deserialize(SqliteGraphJson.Default.ReviewTicket)!.Trail);
        Assert.Equal(2, (await host.Store.GetJobAsync(lost.JobId))!.Attempt);
        Assert.Equal(output!.Value.ToArray(), (await host.Store.GetJobOutputAsync(lost.JobId))!.Value.ToArray());
        Assert.Equal(["sqlite-draft", "sqlite-publish"], host.Log.Nodes);
    }

    [Fact]
    public async Task AGraphProposal_WaitsForItsApproval_AndTheApprovalDispatchesItOnce_AndFoldsItsOutcome()
    {
        await using var host = SqliteAgentHost.Start();
        var runId = await host.Agents.StartAsync<SqliteRefundGraph, RefundTicket>(new RefundTicket("ORD-G", 120m));
        await host.AdvanceAsync(TimeSpan.FromSeconds(5));

        var waiting = (await host.Agents.GetRunAsync(runId))!;
        Assert.Equal((AgentRunStatus.Waiting, AgentWaitReason.Approval), (waiting.Status, waiting.Wait?.Reason));
        var approval = waiting.Wait!.Approval!;
        Assert.Equal(("payments.refund", "ORD-G"), (approval.Effect, approval.Parameters.GetProperty("orderId").GetString()));
        Assert.Empty(host.Refunds.Keys);

        Assert.Equal(AgentApprovalResult.Posted, await host.Agents.ApproveAsync(runId, approval.ActionHash, "bob"));
        await host.AdvanceAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(AgentApprovalResult.AlreadyPresent, await host.Agents.ApproveAsync(runId, approval.ActionHash, "bob"));
        await host.AdvanceAsync(TimeSpan.FromSeconds(10));

        var run = (await host.Agents.GetRunAsync(runId))!;
        var key = approval.ActionId.ToString("D");
        Assert.Equal((AgentRunStatus.Completed, $"refunded {key}"), (run.Status, run.State.GetProperty("Outcome").GetString()));
        Assert.Equal([key], host.Refunds.Keys);
        Assert.Equal("sqlite-refund", run.History[0].Node);
    }
}

public sealed record ReviewTicket(string Title, List<string> Trail, string? AnsweredBy = null)
{
    public ReviewTicket With(string mark) => this with { Trail = [.. Trail, mark] };
}

public sealed class SqliteDraftNode(AgentLog log) : IAgentStep<ReviewTicket>
{
    public ValueTask<ReviewTicket> RunAsync(ReviewTicket state, AgentContext context)
    {
        log.Ran(context);
        return ValueTask.FromResult(state.With("draft"));
    }
}

public sealed class SqliteChaseNode(AgentLog log) : IAgentStep<ReviewTicket>
{
    public ValueTask<ReviewTicket> RunAsync(ReviewTicket state, AgentContext context)
    {
        log.Ran(context);
        return ValueTask.FromResult(state.With("chase"));
    }
}

public sealed class SqlitePublishNode(AgentLog log) : IAgentStep<ReviewTicket>
{
    public ValueTask<ReviewTicket> RunAsync(ReviewTicket state, AgentContext context)
    {
        log.Ran(context);
        return ValueTask.FromResult(state.With("publish"));
    }
}

public sealed class SqliteReviewGraph : IAgent<ReviewTicket>
{
    public static readonly TimeSpan Patience = TimeSpan.FromSeconds(30);

    public static AgentDefinition Definition { get; } = AgentGraph<ReviewTicket>
        .Create("sqlite-review")
        .Then<SqliteDraftNode>()
        .WaitFor<Answer>(
            timeout: Patience,
            onSignal: (s, answer) => s.With("answered") with { AnsweredBy = answer.By },
            onTimeout: late => late.Then<SqliteChaseNode>())
        .Then<SqlitePublishNode>()
        .Build();
}

public sealed class SqliteRefundGraph : IAgent<RefundTicket>
{
    public static AgentDefinition Definition { get; } = AgentGraph<RefundTicket>
        .Create("sqlite-refund-graph")
        .Requires("payments.refund")
        .Propose<SqliteRefund, SqliteRefundReceipt>(
            s => new SqliteRefund(s.OrderId, s.Amount),
            onOutcome: (s, outcome) => s with
            {
                Outcome = outcome is EffectOutcome<SqliteRefundReceipt>.Succeeded paid ? $"refunded {paid.Result.RefundId}" : "not refunded",
            })
        .Build();
}

[JsonSerializable(typeof(ReviewTicket))]
[JsonSerializable(typeof(Answer))]
[JsonSerializable(typeof(RefundTicket))]
[JsonSerializable(typeof(SqliteRefund))]
[JsonSerializable(typeof(SqliteRefundReceipt))]
public partial class SqliteGraphJson : JsonSerializerContext;
