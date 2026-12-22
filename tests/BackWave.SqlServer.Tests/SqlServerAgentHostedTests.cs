using BackWave.Core;
using BackWave.Hosting;
using BackWave.Pro.Agents;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace BackWave.SqlServer.Tests;

/// <summary>
/// Agents on SQL Server in a Generic Host with real workers and the wall clock: a run fans out, joins, waits for a
/// signal, and waits for the approval of its effect, then completes with the effect run once. SQL Server sends no
/// wake-up hint, so each node that a signal, an approval, or a join wakes waits for the next poll of the worker.
/// </summary>
[Collection("sqlserver")]
public sealed class SqlServerAgentHostedTests
{
    [Fact]
    public async Task ARunOnTheHostedRuntime_FansOutJoinsTakesASignalAndAnApproval_AndCompletesWithItsEffectRunOnce()
    {
        var store = await SqlServerTestDatabase.CreateFreshStoreAsync();
        using var host = new HostBuilder()
            .ConfigureServices(services => services
                .AddSingleton<NapLog>()
                .AddSingleton<RefundLedger>()
                .AddBackWave(backwave => backwave
                    .UseStore(store)
                    .AddWorkerGroup(new WorkerGroupOptions { Name = "agents", Policy = new DispatchPolicy.Strict(["default"]) }))
                .UseAgents(agents =>
                {
                    agents.Add<SqlServerPipelineAgent>(o => o.Json(SqlServerAgentJson.Default));
                    agents.UseGovernance(governance => governance
                        .Effect<SqlServerRefund, SqlServerRefundReceipt, SqlServerRefundHandler>()
                        .Policy<SqlServerRefund>(
                            "refund-approval",
                            r => r.Approver is null ? PolicyDecision.RequireApproval("every refund needs an approval") : PolicyDecision.Allow));
                }))
            .Build();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        await host.StartAsync(timeout.Token);
        try
        {
            var agents = host.Services.GetRequiredService<IAgentClient>();
            var runId = await agents.StartAsync<SqlServerPipelineAgent, RefundTicket>(new RefundTicket("ORD-H", 150m), cancellationToken: timeout.Token);

            await UntilWaitingAsync(agents, runId, AgentWaitReason.Signal, timeout.Token);
            Assert.Equal(AgentSignalResult.Posted, await agents.SignalAsync(runId, new SqlServerNudge("refund"), "nudge-1", cancellationToken: timeout.Token));
            var approval = (await UntilWaitingAsync(agents, runId, AgentWaitReason.Approval, timeout.Token)).Approval!;
            Assert.Equal(AgentApprovalResult.Posted, await agents.ApproveAsync(runId, approval.ActionHash, "bob", timeout.Token));
            var run = await agents.WaitAsync(runId, TimeSpan.FromMilliseconds(50), timeout.Token);

            Assert.Equal((AgentRunStatus.Completed, "refunded"), (run.Status, run.State.GetProperty("Outcome").GetString()));
            Assert.Equal(1, host.Services.GetRequiredService<RefundLedger>().Count);
            Assert.Equal(["Search", "Search", "Gather", "Await", "Await", "Report"], host.Services.GetRequiredService<NapLog>().Nodes);
        }
        finally
        {
            await host.StopAsync(CancellationToken.None);
        }
    }

    private static async Task<AgentWait> UntilWaitingAsync(IAgentClient agents, Guid runId, AgentWaitReason reason, CancellationToken cancellationToken)
    {
        while (true)
        {
            var run = await agents.GetRunAsync(runId, cancellationToken);
            if (run?.Wait is { } wait && wait.Reason == reason)
            {
                return wait;
            }
            Assert.False(
                run?.Status is AgentRunStatus.Completed or AgentRunStatus.Failed or AgentRunStatus.Cancelled or AgentRunStatus.Drained,
                $"The run ended {run?.Status} before it waited for {reason}.");
            await Task.Delay(50, cancellationToken);
        }
    }
}

/// <summary>Searches two sources in parallel, joins, waits for a nudge, then proposes a refund that needs an approval.</summary>
[Agent("sqlserver-pipeline", Requires = ["payments.refund"])]
public partial class SqlServerPipelineAgent(NapLog log)
{
    [AgentNode(Start = true)]
    public NodeResult<RefundTicket> Plan(RefundTicket state) => FanOut(
        Next.Gather(state),
        ("web", Next.Search(state)),
        ("docs", Next.Search(state)));

    [AgentNode]
    public NodeResult<RefundTicket> Search(RefundTicket state, AgentContext context)
    {
        log.Ran(context);
        return Complete(state);
    }

    [AgentNode]
    public NodeResult<RefundTicket> Gather(RefundTicket state, AgentContext context)
    {
        log.Ran(context);
        return Next.Await(state);
    }

    [AgentNode]
    public NodeResult<RefundTicket> Await(RefundTicket state, AgentContext context)
    {
        log.Ran(context);
        return context.Signal<SqlServerNudge>() is null
            ? Suspend.For<SqlServerNudge>(state)
            : Effect(state, new SqlServerRefund(state.OrderId, state.Amount), then: Next.Report);
    }

    [AgentNode]
    public NodeResult<RefundTicket> Report(RefundTicket state, AgentContext context)
    {
        log.Ran(context);
        return Complete(state with { Outcome = context.Outcome<SqlServerRefundReceipt>() is EffectOutcome<SqlServerRefundReceipt>.Succeeded ? "refunded" : "not refunded" });
    }
}
