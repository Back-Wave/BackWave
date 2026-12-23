using System.Text.Json.Serialization;
using BackWave.Core;
using BackWave.Driver;
using BackWave.Jobs;
using BackWave.Operations;
using BackWave.Pro.Agents;
using BackWave.Storage;
using BackWave.Testing;
using Microsoft.Extensions.DependencyInjection;

namespace BackWave.Oracle.Tests;

/// <summary>
/// An agent run on Oracle, which a deterministic pump drives at instants the test picks. A delay that a Drain
/// wakes while a Disable holds the run keeps its due time when the Drain ends first, and the run ends drained
/// when the Disable ends first.
/// </summary>
[Collection("oracle")]
public sealed class OracleAgentDelayTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ADelayThatADrainWakesWhileADisableHoldsTheRun_WaitsUntilItsDueTime_WhenTheDrainEndsFirst(bool disableFirst)
    {
        var host = await OracleAgentHost.StartAsync();
        var (runId, delay, disable, drain) = await DelayWokenUnderADisableAsync(host, disableFirst);

        await host.Operator.LiftControlAsync(drain.ControlId, "bob");
        await host.AdvanceAsync(TimeSpan.FromMinutes(1));
        Assert.Equal(new AgentWait(AgentWaitReason.Paused, null), (await host.Agents.GetRunAsync(runId))!.Wait);
        await host.Operator.LiftControlAsync(disable.ControlId, "bob");
        await host.AdvanceAsync(TimeSpan.FromMinutes(1));

        var run = (await host.Agents.GetRunAsync(runId))!;
        Assert.Equal((AgentRunStatus.Waiting, delay), (run.Status, run.Wait));
        Assert.Equal(["Sleep"], host.Log.Nodes);

        await host.AdvanceToAsync(delay.Until!.Value);

        run = (await host.Agents.GetRunAsync(runId))!;
        Assert.Equal(AgentRunStatus.Completed, run.Status);
        Assert.Equal(["Sleep", "Wake"], run.History.Select(h => h.Node));
        Assert.Equal(["Sleep", "Wake"], host.Log.Nodes);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ADelayThatADrainWakesWhileADisableHoldsTheRun_EndsDrained_WhenTheDisableEndsFirst(bool disableFirst)
    {
        var host = await OracleAgentHost.StartAsync();
        var (runId, delay, disable, drain) = await DelayWokenUnderADisableAsync(host, disableFirst);

        await host.Operator.LiftControlAsync(disable.ControlId, "bob");
        await host.AdvanceAsync(TimeSpan.FromMinutes(1));
        Assert.Equal(AgentRunStatus.Drained, (await host.Agents.GetRunAsync(runId))!.Status);
        await host.Operator.LiftControlAsync(drain.ControlId, "bob");
        await host.AdvanceToAsync(delay.Until!.Value);

        Assert.Equal(AgentRunStatus.Drained, (await host.Agents.GetRunAsync(runId))!.Status);
        Assert.Equal(["Sleep"], host.Log.Nodes);
    }

    [Fact]
    public async Task ADelayThatEndsBetweenTwoMicroseconds_RunsItsNode_WhenTheClockStandsAtTheDueTimeTheRunReports()
    {
        var host = await OracleAgentHost.StartAsync(OracleAgentHost.T0.AddTicks(5));
        var runId = await host.Agents.StartAsync<OracleSleeperAgent, NapState>(new NapState("start"));
        await host.AdvanceAsync(TimeSpan.Zero);
        var due = (await host.Agents.GetRunAsync(runId))!.Wait!.Until!.Value;

        await host.AdvanceToAsync(due).WaitAsync(TimeSpan.FromSeconds(30));

        var run = (await host.Agents.GetRunAsync(runId))!;
        Assert.Equal(AgentRunStatus.Completed, run.Status);
        Assert.Equal(["Sleep", "Wake"], run.History.Select(h => h.Node));
        Assert.Equal(["Sleep", "Wake"], host.Log.Nodes);
    }

    /// <summary>
    /// A run that waits on its delay, with a run Disable and a run Drain applied in the order
    /// <paramref name="disableFirst"/> names, after the Drain's sweep woke the delay into the Disable's hold.
    /// </summary>
    private static async Task<(Guid RunId, AgentWait Delay, AgentControl Disable, AgentControl Drain)> DelayWokenUnderADisableAsync(
        OracleAgentHost host, bool disableFirst)
    {
        var runId = await host.Agents.StartAsync<OracleSleeperAgent, NapState>(new NapState("start"));
        await host.AdvanceAsync(TimeSpan.Zero);
        var delay = (await host.Agents.GetRunAsync(runId))!.Wait!;
        Assert.Equal(new AgentWait(AgentWaitReason.Delay, OracleAgentHost.T0 + OracleSleeperAgent.Nap), delay);

        var verbs = disableFirst ? new[] { ControlVerb.Disable, ControlVerb.Drain } : [ControlVerb.Drain, ControlVerb.Disable];
        var applied = new Dictionary<ControlVerb, AgentControl>();
        foreach (var verb in verbs)
        {
            applied[verb] = await host.Operator.ApplyControlAsync(
                new AgentControlRequest { Verb = verb, Scope = AgentControlScope.Run(runId), Actor = "alice", Reason = "incident" });
        }
        await host.AdvanceAsync(TimeSpan.FromMinutes(1));
        Assert.Equal(new AgentWait(AgentWaitReason.Paused, null), (await host.Agents.GetRunAsync(runId))!.Wait);
        return (runId, delay, applied[ControlVerb.Disable], applied[ControlVerb.Drain]);
    }
}

/// <summary>Agents on a fresh Oracle store, run by one deterministic pump on a clock that moves only when the test moves it.</summary>
internal sealed class OracleAgentHost : TimeProvider
{
    public static readonly DateTimeOffset T0 = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    private readonly DeterministicPump _pump;

    private readonly OracleJobStore _store;

    private readonly JobRegistry _registry;

    private readonly IServiceProvider _services;

    private OracleAgentHost(OracleJobStore store, DateTimeOffset start)
    {
        Now = start;
        _store = store;
        var services = new ServiceCollection().AddSingleton<NapLog>().AddSingleton<RefundLedger>();
        services.UseAgents(agents =>
        {
            agents.Controls.AuthorizeCancel = agents.Controls.AuthorizeDisable = agents.Controls.AuthorizeDrain = agents.Controls.AuthorizeView =
                agents.Controls.AuthorizeQuarantine = agents.Controls.AuthorizeRelease = (_, _) => ValueTask.FromResult(true);
            agents.Add<OracleSleeperAgent>(o => o.Json(OracleAgentJson.Default));
            agents.Add<OracleSurveyAgent>(o => o.Json(OracleAgentJson.Default));
            agents.Add<OracleRefundAgent>(o => o.Json(OracleAgentJson.Default));
            agents.Add<OracleWaiterAgent>(o => o.Json(OracleAgentJson.Default));
            agents.UseGovernance(governance => governance
                .Effect<OracleRefund, OracleRefundReceipt, OracleRefundHandler>()
                .Policy<OracleRefund>(
                    "refund-approval",
                    r => r.Approver is null ? PolicyDecision.RequireApproval("every refund needs an approval") : PolicyDecision.Allow));
        });
        var provider = services.BuildServiceProvider();
        var registry = new JobRegistry(provider.GetServices<JobRegistration>());
        (_registry, _services) = (registry, provider);
        Log = provider.GetRequiredService<NapLog>();
        Agents = new BackWaveClient(store, registry, this).Agents(provider);
        Operator = new BackWaveOperator(store, this).Agents(provider);
        var driver = new NodeDriver(new NodeOptions
        {
            WorkerId = "oracle-agents",
            Policy = new DispatchPolicy.Strict([.. registry.Registrations.Select(r => r.Queue).Append("default").Distinct().Order()]),
            RetryOverrides = registry.RetryOverrides,
        });
        _pump = new DeterministicPump(driver, store, registry, provider, this);
    }

    public DateTimeOffset Now { get; private set; }

    public IAgentClient Agents { get; }

    public AgentOperator Operator { get; }

    public NapLog Log { get; }

    public RefundLedger Refunds => _services.GetRequiredService<RefundLedger>();

    public IJobStore Store => _store;

    public static async Task<OracleAgentHost> StartAsync(DateTimeOffset? start = null)
        => new(await OracleTestDatabase.CreateFreshStoreAsync(), start ?? T0);

    public override DateTimeOffset GetUtcNow() => Now;

    /// <summary>Runs what is due now, then moves the clock one second at a time for <paramref name="duration"/>, running what is due at each.</summary>
    public async Task AdvanceAsync(TimeSpan duration)
    {
        var target = Now + duration;
        await RunDueAsync();
        while (Now < target)
        {
            Now += TimeSpan.FromSeconds(1);
            await RunDueAsync();
        }
    }

    /// <summary>Moves the clock to <paramref name="at"/> at once and runs what is due then.</summary>
    public async Task AdvanceToAsync(DateTimeOffset at)
    {
        Now = at;
        await RunDueAsync();
    }

    /// <summary>Claims one job due at <see cref="Now"/> as another worker, runs its handler, and reports its success with its output.</summary>
    public async Task RunOneAsync()
    {
        var job = Assert.Single(await _store.ClaimAsync(
            new ClaimRequest("oracle-agents-step", [.. _registry.Registrations.Select(r => r.Queue).Distinct()], 1, TimeSpan.FromSeconds(30), Now)));
        var registration = _registry.Registrations.Single(r => r.WireName == job.WireName);
        var context = new JobContext
        {
            JobId = job.JobId,
            Attempt = job.Attempt,
            DependencyResolver = new StoreDependencyResolver(_store),
            Payload = job.Payload,
            Registry = _registry,
            RunningWireName = job.WireName,
            Store = _store,
            Clock = this,
            WorkflowId = job.WorkflowId,
        };
        using (var scope = _services.CreateScope())
        {
            await registration.Execute(scope.ServiceProvider, registration.Deserialize(job.Payload), context, CancellationToken.None);
        }
        if (await _store.ReportOutcomeAsync(job.JobId, "oracle-agents-step", job.Attempt, new JobOutcome.Success(), Now, output: context.BufferedOutput)
            is not OutcomeResult.StaleLease)
        {
            context.OnOutcomeApplied?.Invoke();
        }
    }

    /// <summary>Runs what is due at <see cref="Now"/>, and waits for each handler's store calls, so the clock never moves under one.</summary>
    private async Task RunDueAsync()
    {
        await _pump.PumpAsync(Now);
        while (_pump.HasWorkInFlight)
        {
            await Task.Delay(5);
            await _pump.PumpAsync(Now);
        }
    }
}

public sealed record NapState(string Path);

/// <summary>The nodes the sleeper ran, in order.</summary>
public sealed class NapLog
{
    private readonly List<string> _nodes = [];

    public IReadOnlyList<string> Nodes
    {
        get
        {
            lock (_nodes)
            {
                return [.. _nodes];
            }
        }
    }

    public void Ran(AgentContext context)
    {
        lock (_nodes)
        {
            _nodes.Add(context.Node);
        }
    }
}

/// <summary>Waits thirty days, then wakes and completes.</summary>
[Agent("oracle-sleeper")]
public partial class OracleSleeperAgent(NapLog log)
{
    public static readonly TimeSpan Nap = TimeSpan.FromDays(30);

    [AgentNode(Start = true)]
    public NodeResult<NapState> Sleep(NapState state, AgentContext context)
    {
        log.Ran(context);
        return Delay(Nap, Next.Wake(state with { Path = "slept" }));
    }

    [AgentNode]
    public NodeResult<NapState> Wake(NapState state, AgentContext context)
    {
        log.Ran(context);
        return Complete(state with { Path = state.Path + " and woke" });
    }
}

/// <summary>Searches two sources in parallel and joins what each branch found.</summary>
[Agent("oracle-survey")]
public partial class OracleSurveyAgent(NapLog log)
{
    [AgentNode(Start = true)]
    public NodeResult<NapState> Plan(NapState state) => FanOut(
        Next.Merge(state),
        ("web", Next.Search(state with { Path = "web" })),
        ("docs", Next.Search(state with { Path = "docs" })));

    [AgentNode]
    public NodeResult<NapState> Search(NapState state, AgentContext context)
    {
        log.Ran(context);
        return Complete(state);
    }

    [AgentNode]
    public NodeResult<NapState> Merge(NapState state, AgentContext context)
    {
        log.Ran(context);
        return Complete(state);
    }
}

[JsonSerializable(typeof(NapState))]
[JsonSerializable(typeof(RefundTicket))]
[JsonSerializable(typeof(OracleRefund))]
[JsonSerializable(typeof(OracleRefundReceipt))]
[JsonSerializable(typeof(OracleNudge))]
public partial class OracleAgentJson : JsonSerializerContext;
