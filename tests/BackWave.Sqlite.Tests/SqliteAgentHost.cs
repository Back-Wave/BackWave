using System.Text.Json.Serialization;
using BackWave.Core;
using BackWave.Driver;
using BackWave.Jobs;
using BackWave.Operations;
using BackWave.Pro;
using BackWave.Pro.Agents;
using BackWave.Storage;
using BackWave.Testing;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;

namespace BackWave.Sqlite.Tests;

internal sealed class SqliteAgentHost : TimeProvider, IAsyncDisposable
{
    public static readonly DateTimeOffset T0 = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    public static readonly TimeSpan Lease = TimeSpan.FromSeconds(30);

    private readonly TempSqliteStore _temp;

    private readonly DeterministicPump _pump;

    private readonly ServiceProvider _services;

    private readonly JobRegistry _registry;

    private SqliteAgentHost(TempSqliteStore temp, int? nodesPerSegment)
    {
        Now = T0;
        _temp = temp;
        var services = new ServiceCollection().AddSingleton<AgentLog>().AddSingleton<RefundLedger>();
        services.UseAgents(agents =>
        {
            agents.Controls.AuthorizeCancel = agents.Controls.AuthorizeDisable = agents.Controls.AuthorizeDrain = agents.Controls.AuthorizeView =
                agents.Controls.AuthorizeBudget = agents.Controls.AuthorizeQuarantine = (_, _) => ValueTask.FromResult(true);
            agents.Controls.AuthorizeViewGovernance = (_, _) => ValueTask.FromResult<GovernanceAccess?>(GovernanceAccess.Everything);
            agents.Add<SqliteSleeperAgent>(Options);
            agents.Add<SqliteSurveyAgent>(Options);
            agents.Add<SqliteCollectorAgent>(Options);
            agents.Add<SqliteTallyAgent>(Options);
            agents.Add<SqliteCounterAgent>(Options);
            agents.Add<SqliteRefundAgent>(Options);
            agents.Add<SqliteReviewGraph>(o => o.Json(SqliteGraphJson.Default));
            agents.Add<SqliteRefundGraph>(o => o.Json(SqliteGraphJson.Default));
            agents.UseGovernance(governance => governance
                .Effect<SqliteRefund, SqliteRefundReceipt, SqliteRefundHandler>()
                .Policy<SqliteRefund>(
                    "refund-approval",
                    r => r.Approver is null ? PolicyDecision.RequireApproval("every refund needs an approval") : PolicyDecision.Allow));

            void Options(AgentOptions options)
            {
                options.Json(SqliteAgentJson.Default);
                if (nodesPerSegment is { } nodes)
                {
                    options.Limits(l => l.NodesPerSegment = nodes);
                }
            }
        });
        _services = services.BuildServiceProvider();
        var registry = _registry = new JobRegistry(_services.GetServices<JobRegistration>());
        Log = _services.GetRequiredService<AgentLog>();
        Refunds = _services.GetRequiredService<RefundLedger>();
        Agents = new BackWaveClient(temp.Store, registry, this).Agents(_services);
        Operator = new BackWaveOperator(temp.Store, this).Agents(_services);
        var driver = new NodeDriver(new NodeOptions
        {
            WorkerId = "sqlite-agents",
            Policy = new DispatchPolicy.Strict([.. registry.Registrations.Select(r => r.Queue).Append("default").Distinct().Order()]),
            RetryOverrides = registry.RetryOverrides,
        });
        _pump = new DeterministicPump(driver, temp.Store, registry, _services, this);
    }

    public DateTimeOffset Now { get; private set; }

    public IAgentClient Agents { get; }

    public AgentOperator Operator { get; }

    public AgentLog Log { get; }

    public RefundLedger Refunds { get; }

    public SqliteJobStore Store => _temp.Store;

    public string Path => _temp.Path;

    public static SqliteAgentHost Start(string tablePrefix = "backwave", int? nodesPerSegment = null)
        => new(TempSqliteStore.Create(tablePrefix: tablePrefix), nodesPerSegment);

    public override DateTimeOffset GetUtcNow() => Now;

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

    public async Task AdvanceToAsync(DateTimeOffset at)
    {
        Now = at;
        await RunDueAsync();
    }

    public async Task RunOneAsync()
    {
        var (job, context) = await RunAttemptAsync();
        if (await Store.ReportOutcomeAsync(job.JobId, "sqlite-agents-step", job.Attempt, new JobOutcome.Success(), Now, output: context.BufferedOutput)
            is not OutcomeResult.StaleLease)
        {
            context.OnOutcomeApplied?.Invoke();
        }
    }

    /// <summary>
    /// Claims the one due job and runs it to the end of its handler without reporting its outcome. The handler reads
    /// and writes through <paramref name="store"/>, or through the host's store when it is null.
    /// </summary>
    public async Task<(JobRecord Job, ReadOnlyMemory<byte>? Output)> RunOneWithoutOutcomeAsync(IJobStore? store = null)
    {
        var (job, context) = await RunAttemptAsync(store);
        return (job, context.BufferedOutput);
    }

    private async Task<(JobRecord Job, JobContext Context)> RunAttemptAsync(IJobStore? store = null)
    {
        var job = Assert.Single(await Store.ClaimAsync(
            new ClaimRequest("sqlite-agents-step", [.. _registry.Registrations.Select(r => r.Queue).Distinct()], 1, Lease, Now)));
        var registration = _registry.Registrations.Single(r => r.WireName == job.WireName);
        var context = new JobContext
        {
            JobId = job.JobId,
            Attempt = job.Attempt,
            DependencyResolver = new StoreDependencyResolver(Store),
            Payload = job.Payload,
            Registry = _registry,
            RunningWireName = job.WireName,
            Store = store ?? Store,
            Clock = this,
            WorkflowId = job.WorkflowId,
        };
        using (var scope = _services.CreateScope())
        {
            await registration.Execute(scope.ServiceProvider, registration.Deserialize(job.Payload), context, CancellationToken.None);
        }
        return (job, context);
    }

    public async Task<IReadOnlyList<IReadOnlyList<JobRecord>>> MembersAsync(AgentRun run)
    {
        var members = new List<IReadOnlyList<JobRecord>>();
        foreach (var segment in run.Segments)
        {
            members.Add((await Store.GetWorkflowAsync(segment))!.Members);
        }
        return members;
    }

    public async Task<SqliteConnection> OpenAsync()
    {
        var connection = new SqliteConnection($"Data Source={Path}");
        await connection.OpenAsync();
        return connection;
    }

    public async ValueTask DisposeAsync()
    {
        await _services.DisposeAsync();
        await _temp.DisposeAsync();
    }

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

public sealed record CollectState(List<string> Answers, int Wanted);

public sealed record TallyState(int Count, int Limit, string? Answer = null);

public sealed record CountState(int Count, int Limit);

public sealed record RefundTicket(string OrderId, decimal Amount, string? Outcome = null);

public sealed record SqliteRefundReceipt(string RefundId);

[AgentSignal("answer")]
public sealed partial record Answer(string By);

public sealed class AgentLog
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

    public int Count
    {
        get
        {
            lock (_nodes)
            {
                return _nodes.Count;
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

[Agent("sqlite-sleeper")]
public partial class SqliteSleeperAgent(AgentLog log)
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

[Agent("sqlite-survey")]
public partial class SqliteSurveyAgent(AgentLog log)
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

[Agent("sqlite-collector")]
public partial class SqliteCollectorAgent(AgentLog log)
{
    [AgentNode(Start = true)]
    public NodeResult<CollectState> Collect(CollectState state, AgentContext context)
    {
        log.Ran(context);
        if (context.Signal<Answer>() is { } answer)
        {
            state = state with { Answers = [.. state.Answers, answer.By] };
        }
        return state.Answers.Count < state.Wanted ? Suspend.For<Answer>(state) : Complete(state);
    }
}

[Agent("sqlite-tally")]
public partial class SqliteTallyAgent(AgentLog log)
{
    [AgentNode(Start = true)]
    public NodeResult<TallyState> Count(TallyState state, AgentContext context)
    {
        log.Ran(context);
        if (context.Signal<Answer>() is { } answer)
        {
            return Complete(state with { Answer = answer.By });
        }
        return state.Count < state.Limit ? Next.Count(state with { Count = state.Count + 1 }) : Suspend.For<Answer>(state);
    }
}

[Agent("sqlite-counter")]
public partial class SqliteCounterAgent(AgentLog log)
{
    [AgentNode(Start = true)]
    public NodeResult<CountState> Count(CountState state, AgentContext context)
    {
        log.Ran(context);
        return state.Count < state.Limit ? Next.Count(state with { Count = state.Count + 1 }) : Complete(state);
    }
}

[Effect("payments.refund", Requires = ["payments.refund"])]
public sealed partial record SqliteRefund(string OrderId, decimal Amount) : IEffect<SqliteRefundReceipt>;

public sealed class RefundLedger
{
    private readonly List<string> _keys = [];

    public IReadOnlyList<string> Keys
    {
        get
        {
            lock (_keys)
            {
                return [.. _keys];
            }
        }
    }

    public void Refunded(string key)
    {
        lock (_keys)
        {
            _keys.Add(key);
        }
    }
}

public sealed class SqliteRefundHandler(RefundLedger ledger) : IEffectHandler<SqliteRefund, SqliteRefundReceipt>
{
    public ValueTask<SqliteRefundReceipt> DispatchAsync(SqliteRefund effect, EffectContext context, CancellationToken cancellationToken)
    {
        ledger.Refunded(context.IdempotencyKey);
        return ValueTask.FromResult(new SqliteRefundReceipt(context.IdempotencyKey));
    }
}

[Agent("sqlite-refunder", Requires = ["payments.refund"])]
public partial class SqliteRefundAgent
{
    [AgentNode(Start = true)]
    public NodeResult<RefundTicket> Propose(RefundTicket state)
        => Effect(state, new SqliteRefund(state.OrderId, state.Amount), then: Next.Report);

    [AgentNode]
    public NodeResult<RefundTicket> Report(RefundTicket state, AgentContext context)
        => Complete(state with { Outcome = context.Outcome<SqliteRefundReceipt>() is EffectOutcome<SqliteRefundReceipt>.Succeeded ? "refunded" : "not refunded" });
}

[JsonSerializable(typeof(NapState))]
[JsonSerializable(typeof(CollectState))]
[JsonSerializable(typeof(TallyState))]
[JsonSerializable(typeof(CountState))]
[JsonSerializable(typeof(Answer))]
[JsonSerializable(typeof(RefundTicket))]
[JsonSerializable(typeof(SqliteRefund))]
[JsonSerializable(typeof(SqliteRefundReceipt))]
public partial class SqliteAgentJson : JsonSerializerContext;
