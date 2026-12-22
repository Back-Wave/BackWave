using System.Text.Json.Serialization;
using BackWave.Core;
using BackWave.Driver;
using BackWave.Jobs;
using BackWave.Operations;
using BackWave.Pro.Agents;
using BackWave.Storage;
using BackWave.Testing;
using Microsoft.Extensions.DependencyInjection;

namespace BackWave.SqlServer.Tests;

/// <summary>Agents on a fresh SQL Server store, run by one deterministic pump on a clock that moves only when the test moves it.</summary>
internal sealed class SqlServerAgentHost : TimeProvider
{
    public static readonly DateTimeOffset T0 = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    public static readonly TimeSpan Lease = TimeSpan.FromSeconds(30);

    private readonly DeterministicPump _pump;

    private readonly SqlServerJobStore _store;

    private readonly JobRegistry _registry;

    private readonly IServiceProvider _services;

    private SqlServerAgentHost(SqlServerJobStore store, DateTimeOffset start, int? nodesPerSegment)
    {
        Now = start;
        _store = store;
        var services = new ServiceCollection().AddSingleton<NapLog>().AddSingleton<RefundLedger>();
        services.UseAgents(agents =>
        {
            agents.Controls.AuthorizeCancel = agents.Controls.AuthorizeDisable = agents.Controls.AuthorizeDrain = agents.Controls.AuthorizeView =
                agents.Controls.AuthorizeQuarantine = agents.Controls.AuthorizeRelease = (_, _) => ValueTask.FromResult(true);
            agents.Add<SqlServerSleeperAgent>(Options);
            agents.Add<SqlServerSurveyAgent>(Options);
            agents.Add<SqlServerRefundAgent>(Options);
            agents.Add<SqlServerWaiterAgent>(Options);
            agents.Add<SqlServerCounterAgent>(Options);
            agents.Add<SqlServerCollectorAgent>(Options);
            agents.UseGovernance(governance => governance
                .Effect<SqlServerRefund, SqlServerRefundReceipt, SqlServerRefundHandler>()
                .Policy<SqlServerRefund>(
                    "refund-approval",
                    r => r.Approver is null ? PolicyDecision.RequireApproval("every refund needs an approval") : PolicyDecision.Allow));

            void Options(AgentOptions options)
            {
                options.Json(SqlServerAgentJson.Default);
                if (nodesPerSegment is { } nodes)
                {
                    options.Limits(l => l.NodesPerSegment = nodes);
                }
            }
        });
        var provider = services.BuildServiceProvider();
        var registry = new JobRegistry(provider.GetServices<JobRegistration>());
        (_registry, _services) = (registry, provider);
        Log = provider.GetRequiredService<NapLog>();
        Agents = new BackWaveClient(store, registry, this).Agents(provider);
        Operator = new BackWaveOperator(store, this).Agents(provider);
        var driver = new NodeDriver(new NodeOptions
        {
            WorkerId = "sqlserver-agents",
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

    public SqlServerJobStore Store => _store;

    public static async Task<SqlServerAgentHost> StartAsync(DateTimeOffset? start = null, int? nodesPerSegment = null)
        => new(await SqlServerTestDatabase.CreateFreshStoreAsync(), start ?? T0, nodesPerSegment);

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
        var (job, output) = await RunOneWithoutOutcomeAsync();
        await _store.ReportOutcomeAsync(job.JobId, "sqlserver-agents-step", job.Attempt, new JobOutcome.Success(), Now, output: output);
    }

    /// <summary>Claims one job due at <see cref="Now"/> as another worker and runs its handler, but reports nothing, as a worker killed after the handler would.</summary>
    public async Task<(JobRecord Job, ReadOnlyMemory<byte>? Output)> RunOneWithoutOutcomeAsync()
    {
        var job = Assert.Single(await _store.ClaimAsync(
            new ClaimRequest("sqlserver-agents-step", [.. _registry.Registrations.Select(r => r.Queue).Distinct()], 1, Lease, Now)));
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
        return (job, context.BufferedOutput);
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

public sealed record CountState(int Count, int Limit);

public sealed record CollectState(List<string> Answers, int Wanted);

public sealed record RefundTicket(string OrderId, decimal Amount, string? Outcome = null);

public sealed record SqlServerRefundReceipt(string RefundId);

[AgentSignal("sqlserver-nudge")]
public sealed partial record SqlServerNudge(string Word);

/// <summary>The nodes the agents ran, in order.</summary>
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

/// <summary>The refunds the handler did.</summary>
public sealed class RefundLedger
{
    private int _count;

    public int Count => Volatile.Read(ref _count);

    public void Refunded() => Interlocked.Increment(ref _count);
}

/// <summary>Waits thirty days, then wakes and completes.</summary>
[Agent("sqlserver-sleeper")]
public partial class SqlServerSleeperAgent(NapLog log)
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
[Agent("sqlserver-survey")]
public partial class SqlServerSurveyAgent(NapLog log)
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
        return Complete(state with { Path = "merged" });
    }
}

/// <summary>Waits for a nudge, then completes with its word.</summary>
[Agent("sqlserver-waiter")]
public partial class SqlServerWaiterAgent(NapLog log)
{
    [AgentNode(Start = true)]
    public NodeResult<NapState> Wait(NapState state, AgentContext context)
    {
        log.Ran(context);
        return context.Signal<SqlServerNudge>() is { } nudge
            ? Complete(state with { Path = $"{state.Path} then {nudge.Word}" })
            : Suspend.For<SqlServerNudge>(state);
    }
}

/// <summary>Counts up to its limit, one node a step, so a small segment limit rolls it over.</summary>
[Agent("sqlserver-counter")]
public partial class SqlServerCounterAgent(NapLog log)
{
    [AgentNode(Start = true)]
    public NodeResult<CountState> Count(CountState state, AgentContext context)
    {
        log.Ran(context);
        return state.Count < state.Limit ? Next.Count(state with { Count = state.Count + 1 }) : Complete(state);
    }
}

/// <summary>Waits for nudges until it has the number it wants, one node a nudge.</summary>
[Agent("sqlserver-collector")]
public partial class SqlServerCollectorAgent(NapLog log)
{
    [AgentNode(Start = true)]
    public NodeResult<CollectState> Collect(CollectState state, AgentContext context)
    {
        log.Ran(context);
        if (context.Signal<SqlServerNudge>() is { } nudge)
        {
            state = state with { Answers = [.. state.Answers, nudge.Word] };
        }
        return state.Answers.Count < state.Wanted ? Suspend.For<SqlServerNudge>(state) : Complete(state);
    }
}

[Effect("sqlserver.refund", Requires = ["payments.refund"])]
public sealed partial record SqlServerRefund(string OrderId, decimal Amount) : IEffect<SqlServerRefundReceipt>;

public sealed class SqlServerRefundHandler(RefundLedger ledger) : IEffectHandler<SqlServerRefund, SqlServerRefundReceipt>
{
    public ValueTask<SqlServerRefundReceipt> DispatchAsync(SqlServerRefund effect, EffectContext context, CancellationToken cancellationToken)
    {
        ledger.Refunded();
        return ValueTask.FromResult(new SqlServerRefundReceipt(context.IdempotencyKey));
    }
}

/// <summary>Proposes a refund that needs an approval, then records how it ended.</summary>
[Agent("sqlserver-refunder", Requires = ["payments.refund"])]
public partial class SqlServerRefundAgent
{
    [AgentNode(Start = true)]
    public NodeResult<RefundTicket> Propose(RefundTicket state)
        => Effect(state, new SqlServerRefund(state.OrderId, state.Amount), then: Next.Report);

    [AgentNode]
    public NodeResult<RefundTicket> Report(RefundTicket state, AgentContext context)
        => Complete(state with { Outcome = context.Outcome<SqlServerRefundReceipt>() is EffectOutcome<SqlServerRefundReceipt>.Succeeded ? "refunded" : "not refunded" });
}

[JsonSerializable(typeof(NapState))]
[JsonSerializable(typeof(CountState))]
[JsonSerializable(typeof(CollectState))]
[JsonSerializable(typeof(RefundTicket))]
[JsonSerializable(typeof(SqlServerRefund))]
[JsonSerializable(typeof(SqlServerRefundReceipt))]
[JsonSerializable(typeof(SqlServerNudge))]
public partial class SqlServerAgentJson : JsonSerializerContext;
