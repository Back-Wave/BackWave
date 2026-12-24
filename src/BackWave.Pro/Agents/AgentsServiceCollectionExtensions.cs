using System.Diagnostics.CodeAnalysis;
using System.Runtime.ExceptionServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using BackWave.Jobs;
using BackWave.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace BackWave.Pro.Agents;

/// <summary>Registers BackWave Agents.</summary>
public static class AgentsServiceCollectionExtensions
{
    /// <summary>
    /// Registers the agents of this host, the <c>agent-slot</c> job that runs their nodes, the
    /// <c>agent-control-sweep</c> job that cancels the runs of a cancel control, the <c>agent-child-watch</c> job
    /// that tells a run how a child run it waits on ended, an hourly cleanup of the
    /// controls of runs that are gone, of the governance records past their retention, and of the budget
    /// reservations of attempts that ended without settling, which it charges at their bound, the pump that sends
    /// governance records to each audit exporter, a refresher that every 2 seconds brings the run summaries that
    /// <see cref="AgentMonitor.ListRunsAsync"/> lists in step with the runs, <see cref="IAgentClient"/>, <see cref="AgentOperator"/>, and
    /// <see cref="AgentMonitor"/>, whose calls and reads each gate of <see cref="AgentsBuilder.Controls"/> denies
    /// until you set it. Call it once, next to <c>AddBackWave</c>, which needs no <c>UseJobs</c> or
    /// <c>UseRegistry</c> when the host runs only agents. A
    /// host that runs only agents and shares a store with another app must put the agents on their own queue
    /// (<c>Queue = "agents"</c>) and serve only that queue: a worker group that claims another app's job types
    /// quarantines them as Unroutable. The host fails to start when the configured store does not keep state
    /// blobs, index runs, keep a signal inbox, keep controls, keep a governance audit trail, keep budgets, continue runs, and
    /// keep run summaries, or when an agent
    /// name, the deployment, or an audit exporter id is longer than the store's
    /// <see cref="StoreBounds.MaxGovernanceTextLength"/>.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="configure">Adds the agents.</param>
    /// <returns>The same service collection.</returns>
    /// <exception cref="InvalidOperationException">
    /// UseAgents was already called on this collection, two agents have the same name, or a graph agent starts a
    /// child run of an agent class that the same call does not add.
    /// </exception>
    /// <example>
    /// <code>
    /// builder.Services.UseAgents(agents => agents
    ///     .Add&lt;ResearchAgent&gt;(o => o.Json(AppJsonContext.Default)));
    /// </code>
    /// </example>
    public static IServiceCollection UseAgents(this IServiceCollection services, Action<AgentsBuilder> configure)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configure);
        if (services.Any(d => d.ServiceType == typeof(AgentCatalog)))
        {
            throw new InvalidOperationException("UseAgents was already called. Add every agent in one UseAgents call.");
        }

        var builder = new AgentsBuilder(services);
        configure(builder);
        var catalog = builder.Build();

        services.AddSingleton(catalog);
        services.AddSingleton(sp => new AgentSlotRunner(
            sp.GetRequiredService<AgentCatalog>(), sp.GetService<ILogger<AgentSlotRunner>>() ?? NullLogger<AgentSlotRunner>.Instance));
        services.TryAddSingleton<IAgentEntropy, RandomAgentEntropy>();
        services.AddSingleton(new JobRegistration
        {
            WireName = AgentSlot.WireName,
            JobType = typeof(AgentSlot),
            Queue = catalog.Queue,
            Deserialize = payload => JsonSerializer.Deserialize(payload.Span, AgentJson.Default.AgentSlot)!,
            Serialize = job => JsonSerializer.SerializeToUtf8Bytes((AgentSlot)job, AgentJson.Default.AgentSlot),
            Execute = (sp, job, context, ct) => sp.GetRequiredService<AgentSlotRunner>().RunAsync(sp, (AgentSlot)job, context, ct),
            RequeueRefusal = AgentSlot.RequeueRefusal,
            CancelRefusal = AgentSlot.OperatorRefusal,
            RescheduleRefusal = AgentSlot.OperatorRefusal,
        });
        services.AddSingleton(new JobRegistration
        {
            WireName = AgentControlSweep.WireName,
            JobType = typeof(AgentControlSweep),
            Queue = catalog.Queue,
            Deserialize = payload => JsonSerializer.Deserialize(payload.Span, AgentJson.Default.AgentControlSweep)!,
            Serialize = job => AgentControlSweep.Payload((AgentControlSweep)job),
            Execute = (sp, job, context, ct) => ((AgentControlSweep)job).RunAsync(
                context, catalog, sp.GetService<ILogger<AgentControlSweep>>() ?? NullLogger<AgentControlSweep>.Instance, ct),
            CancelRefusal = AgentControlSweep.OperatorRefusal,
            RescheduleRefusal = AgentControlSweep.OperatorRefusal,
        });
        services.AddSingleton(new JobRegistration
        {
            WireName = AgentChildWatch.WireName,
            JobType = typeof(AgentChildWatch),
            Queue = catalog.Queue,
            Deserialize = payload => JsonSerializer.Deserialize(payload.Span, AgentJson.Default.AgentChildWatch)!,
            Serialize = job => AgentChildWatch.Payload((AgentChildWatch)job),
            Execute = (_, job, context, ct) => ((AgentChildWatch)job).RunAsync(context, catalog, ct),
            CancelRefusal = AgentChildWatch.OperatorRefusal,
            RescheduleRefusal = AgentChildWatch.OperatorRefusal,
        });
        services.AddSingleton(new ContributedJobsSuffice());
        services.AddSingleton<IAgentClient>(sp => sp.GetRequiredService<BackWaveClient>().Agents(sp));
        services.AddSingleton(sp => sp.GetRequiredService<Operations.BackWaveOperator>().Agents(sp));
        services.AddSingleton(sp => sp.GetRequiredService<Monitor.BackWaveMonitor>().Agents(sp));
        services.AddSingleton<IHostedService, AgentsStartupCheck>();
        services.AddSingleton(sp => new AgentRunSummaryRefresher(
            sp.GetRequiredService<IJobStore>(), catalog, sp.GetService<TimeProvider>() ?? TimeProvider.System,
            sp.GetService<ILogger<AgentRunSummaryRefresher>>() ?? NullLogger<AgentRunSummaryRefresher>.Instance));
        services.AddSingleton<IHostedService>(sp => new AgentRunSummaryService(
            sp.GetRequiredService<AgentRunSummaryRefresher>(),
            sp.GetService<ILogger<AgentRunSummaryService>>() ?? NullLogger<AgentRunSummaryService>.Instance));
        services.AddSingleton(sp => new HarnessPass((store, clock) => new AgentRunSummaryRefresher(
            store, catalog, clock, sp.GetService<ILogger<AgentRunSummaryRefresher>>() ?? NullLogger<AgentRunSummaryRefresher>.Instance).PassAsync));
        services.AddSingleton<IHostedService>(sp => new AgentCleanup(
            sp.GetRequiredService<IJobStore>(), catalog.GovernanceAuditRetention, sp.GetService<TimeProvider>() ?? TimeProvider.System,
            sp.GetService<ILogger<AgentCleanup>>() ?? NullLogger<AgentCleanup>.Instance));
        if (builder.Exporters.Count > 0)
        {
            services.AddSingleton<IHostedService>(sp => new GovernanceExportService(
                sp.GetRequiredService<IJobStore>() is var store && store is IGovernanceAuditStore audit ? audit : throw AgentCatalog.MissingCapability(store),
                sp.GetRequiredService<IServiceScopeFactory>(), builder.Exporters, builder.AuditExport, sp.GetService<TimeProvider>() ?? TimeProvider.System,
                sp.GetService<ILogger<GovernanceExportService>>() ?? NullLogger<GovernanceExportService>.Instance));
        }
        return services;
    }

    /// <summary>The agent client over this BackWave client's store and clock.</summary>
    /// <param name="client">The BackWave client.</param>
    /// <param name="services">The service provider that <c>UseAgents</c> registered into.</param>
    /// <returns>The agent client.</returns>
    public static IAgentClient Agents(this BackWaveClient client, IServiceProvider services)
        => new AgentClient(
            client.Store, client.Clock, services.GetRequiredService<AgentCatalog>(), services.GetRequiredService<IAgentEntropy>(),
            services.GetService<ILogger<AgentClient>>() ?? NullLogger<AgentClient>.Instance);
}

/// <summary>Adds agents in <c>UseAgents</c>.</summary>
public sealed class AgentsBuilder
{
    private static readonly TimeSpan MaxSignalRetention = TimeSpan.FromDays(365);
    private static readonly TimeSpan MaxGovernanceAuditRetention = TimeSpan.FromDays(36_525);

    private readonly IServiceCollection _services;
    private readonly List<(Type, RegisteredAgent)> _agents = [];
    private readonly List<RegisteredExporter> _exporters = [];
    private readonly GovernanceBuilder _governance;

    internal AgentsBuilder(IServiceCollection services)
    {
        _services = services;
        _governance = new GovernanceBuilder(services);
    }

    /// <summary>The deployment every run started in this host records. Defaults to <c>"default"</c>.</summary>
    public string DeploymentId { get; set; } = "default";

    /// <summary>The queue the <c>agent-slot</c> jobs run on. Defaults to <c>"default"</c>.</summary>
    public string Queue { get; set; } = "default";

    /// <summary>
    /// An optional sender check. Return false to refuse the signal, for example from a sender who may not
    /// answer this run. It runs twice. <see cref="IAgentClient.SignalAsync{TSignal}"/> runs it before it posts,
    /// as advice that rejects early: the post then returns <see cref="AgentSignalResult.Rejected"/> and stores
    /// nothing. The waiting node's slot runs it again when it takes the signal, and that check decides: a
    /// refused signal, or one whose check throws, is taken as denied, its node never sees it, and the run waits
    /// for the next signal. With a check set, each signal a run takes gets one governance record of the
    /// decision, which a retry reads back, so the signal is judged once. With none, a run takes each signal as
    /// posted and records nothing. When <see cref="GovernanceBuilder.CheckApprover"/> is not set, it also checks
    /// each approver of <see cref="IAgentClient.ApproveAsync"/> and <see cref="IAgentClient.RejectAsync"/> at
    /// intake, as the sender of a signal named <c>approval:</c> and the action hash.
    /// </summary>
    public Func<AgentSignalRequest, CancellationToken, ValueTask<bool>>? CheckSignal { get; set; }

    /// <summary>
    /// How long a posted signal counts. A signal that no node takes in this time is never taken, and it no
    /// longer counts toward the run's inbox limit or for dedupe, so a retry with its dedupe key posts it again.
    /// The time runs while the run is held: a signal posted during a delay, quarantine, or disable longer than
    /// this expires before the run can take it, so set it longer than the longest such hold. It is deleted
    /// with the run. Defaults to 7 days; at most 365 days.
    /// </summary>
    public TimeSpan SignalRetention { get; set; } = TimeSpan.FromDays(7);

    /// <summary>
    /// How long a governance audit record is kept, from when it was written. The hourly cleanup deletes older
    /// records, except those a quarantine holds and those an audit exporter has not exported yet: a quarantine
    /// keeps every record of the runs in its scope until one full retention window after its release. Records do
    /// not go with their run's jobs. Set it to null to keep every record forever. Defaults to 400 days; at most
    /// 100 years.
    /// </summary>
    public TimeSpan? GovernanceAuditRetention { get; set; } = TimeSpan.FromDays(400);

    /// <summary>
    /// How many times one node execution's lineage may be rerun: a rerun of a rerun counts toward the same
    /// limit, since each one gets a fresh attempt budget. Defaults to 3; at least 1.
    /// </summary>
    public int MaxReruns { get; set; } = 3;

    /// <summary>How the pump sends governance records to the exporters that <see cref="AddAuditExporter{TExporter}"/> adds.</summary>
    public GovernanceExportOptions AuditExport { get; } = new();

    internal IReadOnlyList<RegisteredExporter> Exporters => _exporters;

    /// <summary>
    /// The gates of the <see cref="AgentOperator"/> calls. Every gate denies until it is set, so an operator
    /// call does nothing until the app allows it.
    /// </summary>
    public AgentControlGates Controls { get; } = new();

    /// <summary>
    /// Adds an agent class. Its constructor dependencies resolve from DI, once per node attempt. For a graph
    /// agent, it also adds each step of the graph as scoped, unless the app registered the step first, and each
    /// step's constructor dependencies resolve the same way, and it adds the policy of each
    /// <see cref="AgentGraph{TState}.RequireApproval{TEffect}"/> call, scoped to the agent, as
    /// <see cref="AgentOptions.Policy{TEffect}"/> adds one.
    /// </summary>
    /// <typeparam name="TAgent">An <see cref="AgentAttribute"/> class, or a class whose <c>Definition</c> an <see cref="AgentGraph{TState}"/> builds.</typeparam>
    /// <param name="configure">Sets the agent's state serializer.</param>
    /// <returns>This builder.</returns>
    /// <exception cref="InvalidOperationException">No serializer was set, or it does not list the state type.</exception>
    /// <exception cref="InvalidAgentGraphException">The agent's graph has problems, all listed.</exception>
    public AgentsBuilder Add<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TAgent>(
        Action<AgentOptions> configure)
        where TAgent : class, IAgent
    {
        ArgumentNullException.ThrowIfNull(configure);
        var options = new AgentOptions();
        configure(options);
        var json = options.JsonContext ?? throw new InvalidOperationException(
            $"Agent {typeof(TAgent).Name} has no state serializer. Call o.Json(yourJsonSerializerContext).");
        var agent = DefinitionOf<TAgent>().Bind(json);
        options.LimitSettings.Validate(agent.Definition.Name);
        agent.Limits = options.LimitSettings;
        agent.RunBudgets = options.RunBudgets;
        _governance.AddScoped(agent.Definition.Name, [.. agent.Definition.Policies, .. options.Policies]);
        _agents.Add((typeof(TAgent), agent));
        _services.TryAddScoped<TAgent>();
        foreach (var register in agent.Definition.Registrations)
        {
            register(_services);
        }
        return this;
    }

    /// <summary>
    /// The agent's definition. A graph agent builds it in its static initializer, so a graph with problems
    /// throws here as itself rather than inside a <see cref="TypeInitializationException"/>.
    /// </summary>
    private static AgentDefinition DefinitionOf<TAgent>()
        where TAgent : IAgent
    {
        try
        {
            return TAgent.Definition;
        }
        catch (TypeInitializationException e) when (e.InnerException is InvalidAgentGraphException invalid)
        {
            ExceptionDispatchInfo.Throw(invalid);
            throw;
        }
    }

    /// <summary>
    /// Adds a sink for the governance audit trail. Every process that adds it sends it batches from one shared
    /// cursor under a lease, at least once, in ascending sequence. From its first batch on, the purge keeps every
    /// record it has not exported, past <see cref="GovernanceAuditRetention"/> too, until
    /// <see cref="AgentOperator.RemoveGovernanceExporterAsync"/> removes it. Its constructor dependencies resolve
    /// from DI, once per batch.
    /// </summary>
    /// <typeparam name="TExporter">The sink.</typeparam>
    /// <param name="exporterId">
    /// The exporter's lasting name, at most the store's <see cref="StoreBounds.MaxGovernanceTextLength"/>
    /// characters, which the host checks when it starts. Its cursor is stored under it, so a new name starts
    /// from the first record that is still kept.
    /// </param>
    /// <param name="includeDetail">
    /// Whether the sink gets each record's protected <see cref="GovernanceRecord.Detail"/>, which holds
    /// parameters, policy traces, and free-text reasons. Defaults to false: the sink gets every record with
    /// <see cref="GovernanceRecord.Detail"/> null. Set it to true only for a sink that may hold what
    /// <see cref="GovernanceAccess.ViewSensitiveData"/> guards.
    /// </param>
    /// <returns>This builder.</returns>
    /// <exception cref="ArgumentException"><paramref name="exporterId"/> is empty, or another exporter of this host has it.</exception>
    public AgentsBuilder AddAuditExporter<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TExporter>(
        string exporterId, bool includeDetail = false)
        where TExporter : class, IGovernanceAuditExporter
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(exporterId);
        if (_exporters.Any(e => e.ExporterId == exporterId))
        {
            throw new ArgumentException($"Audit exporter {exporterId} was already added. Give each exporter its own id.", nameof(exporterId));
        }
        _exporters.Add(new RegisteredExporter(exporterId, typeof(TExporter), includeDetail));
        _services.TryAddScoped<TExporter>();
        return this;
    }

    /// <summary>
    /// Registers the governed effects that nodes may propose, and the policies that authorize them. A proposal
    /// of an effect no call registers is denied. Calls add to each other.
    /// </summary>
    /// <param name="configure">Adds the effects, the policies, the constraints, and the external engine.</param>
    /// <returns>This builder.</returns>
    public AgentsBuilder UseGovernance(Action<GovernanceBuilder> configure)
    {
        ArgumentNullException.ThrowIfNull(configure);
        configure(_governance);
        return this;
    }

    internal AgentCatalog Build()
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(DeploymentId);
        ArgumentException.ThrowIfNullOrWhiteSpace(Queue);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(SignalRetention, TimeSpan.Zero);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(SignalRetention, MaxSignalRetention);
        if (GovernanceAuditRetention is { } retention)
        {
            ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(retention, TimeSpan.Zero, nameof(GovernanceAuditRetention));
            ArgumentOutOfRangeException.ThrowIfGreaterThan(retention, MaxGovernanceAuditRetention, nameof(GovernanceAuditRetention));
        }
        AuditExport.Validate();
        ArgumentOutOfRangeException.ThrowIfLessThan(MaxReruns, 1, nameof(MaxReruns));
        return new AgentCatalog(
            DeploymentId, Queue, _agents, SignalRetention, CheckSignal, Controls, GovernanceAuditRetention, [.. _exporters.Select(e => e.ExporterId)],
            _governance.Build()) { MaxReruns = MaxReruns };
    }
}

/// <summary>The options of one agent.</summary>
public sealed class AgentOptions
{
    internal JsonSerializerContext? JsonContext { get; private set; }

    internal AgentLimits LimitSettings { get; } = new();

    internal List<RunBudget> RunBudgets { get; } = [];

    internal List<EffectPolicy> Policies { get; } = [];

    /// <summary>The source-generated serializer context that lists the agent's state type.</summary>
    /// <param name="context">The context.</param>
    /// <returns>These options.</returns>
    public AgentOptions Json(JsonSerializerContext context)
    {
        JsonContext = context ?? throw new ArgumentNullException(nameof(context));
        return this;
    }

    /// <summary>Sets the limits of each run of the agent: how many node executions it may start and how long it may go on.</summary>
    /// <param name="configure">Sets the limits.</param>
    /// <returns>These options.</returns>
    /// <example>
    /// <code>
    /// o.Limits(l => { l.MaxNodeExecutions = 100; l.MaxDuration = TimeSpan.FromHours(2); })
    /// </code>
    /// </example>
    public AgentOptions Limits(Action<AgentLimits> configure)
    {
        ArgumentNullException.ThrowIfNull(configure);
        configure(LimitSettings);
        return this;
    }

    /// <summary>
    /// Gives each run of the agent a budget of its own in <paramref name="unit"/>, which the effects that spend
    /// it (<see cref="GovernanceBuilder.Spend{TEffect, TResult}"/>) draw on, and which every child run draws on too.
    /// It is created when the run starts, in the start's transaction, and deleted with the run.
    /// </summary>
    /// <param name="unit">What it counts.</param>
    /// <param name="mode">Hard or Soft.</param>
    /// <param name="limit">The most one run may spend, 0 or more.</param>
    /// <returns>These options.</returns>
    /// <exception cref="ArgumentException"><paramref name="unit"/> is not valid, or the agent already has a budget of it.</exception>
    public AgentOptions Budget(string unit, BudgetMode mode, long limit)
    {
        GovernanceBuilder.RequireUnit(unit);
        ArgumentOutOfRangeException.ThrowIfNegative(limit);
        if (RunBudgets.Any(b => b.Unit == unit))
        {
            throw new ArgumentException($"The agent already has a budget of {unit}.", nameof(unit));
        }
        RunBudgets.Add(new RunBudget(unit, mode, limit));
        return this;
    }

    /// <summary>
    /// Adds a policy of one effect that decides it only for the runs of this agent. For a run of any other agent it
    /// abstains: it does not run, it does not deny, and it does not cover the effect, so that run's effect is
    /// decided by its own policies and by those of <see cref="GovernanceBuilder.Policy{TEffect}"/>, which decide for
    /// every agent. A child run is decided by the policies of its own agent, not of the run that started it, so
    /// this policy decides a child run only when the child is a run of this agent too. Otherwise it acts as a
    /// policy of <see cref="GovernanceBuilder.Policy{TEffect}"/> does: it must be pure, one allowing policy with
    /// nothing denying allows the effect for this agent, and any policy that denies or throws denies it. The effect and its handler, and the constraints of every effect, are registered in
    /// <see cref="AgentsBuilder.UseGovernance"/>.
    /// </summary>
    /// <typeparam name="TEffect">
    /// The effect it decides, registered with <see cref="GovernanceBuilder.Effect{TEffect, TResult, THandler}"/>.
    /// <c>UseAgents</c> throws <see cref="InvalidOperationException"/> when no <see cref="AgentsBuilder.UseGovernance"/>
    /// call registers it.
    /// </typeparam>
    /// <param name="name">The policy's name, as decision records show it.</param>
    /// <param name="policy">Decides one request of a run of this agent.</param>
    /// <returns>These options.</returns>
    /// <exception cref="ArgumentException"><paramref name="name"/> is null, empty, or white space.</exception>
    /// <exception cref="ArgumentNullException"><paramref name="policy"/> is null.</exception>
    /// <example>
    /// <code>
    /// agents
    ///     .Add&lt;SupportAgent&gt;(o =&gt; o
    ///         .Json(AppJsonContext.Default)
    ///         .Policy&lt;IssueRefund&gt;("refund-limit", r =&gt; r.Effect.Amount &lt;= 50m
    ///             ? PolicyDecision.Allow
    ///             : PolicyDecision.RequireApproval("a refund over 50.00 needs a person")))
    ///     .UseGovernance(g =&gt; g.Effect&lt;IssueRefund, RefundReceipt, RefundHandler&gt;());
    /// </code>
    /// </example>
    public AgentOptions Policy<TEffect>(string name, Func<EffectRequest<TEffect>, PolicyDecision> policy)
        where TEffect : class, IEffectContract
    {
        Policies.Add(EffectPolicy.Of(name, policy));
        return this;
    }
}

/// <summary>
/// Fails host start, before any worker starts, when the store lacks an Agents capability or cannot gate a
/// join on every branch of the largest fan-out.
/// </summary>
internal sealed class AgentsStartupCheck(IJobStore store, AgentCatalog catalog) : IHostedLifecycleService
{
    public Task StartingAsync(CancellationToken cancellationToken)
    {
        if (!AgentCatalog.HasCapabilities(store))
        {
            throw AgentCatalog.MissingCapability(store);
        }
        var maxText = store.Bounds.MaxGovernanceTextLength;
        if (catalog.AgentNames.Prepend(catalog.Deployment).FirstOrDefault(name => name.Length > maxText) is { } tooLong)
        {
            throw new InvalidOperationException(
                $"Every run records its agent name and deployment in the governance audit, and '{tooLong}' is longer than the " +
                $"{maxText} characters {store.GetType().Name} allows. Shorten it, or raise the store's MaxGovernanceTextLength.");
        }
        if (catalog.ExporterIds.FirstOrDefault(id => id.Length > maxText) is { } tooLongId)
        {
            throw new InvalidOperationException(
                $"The store keeps each audit exporter's cursor under its id, and '{tooLongId}' is longer than the " +
                $"{maxText} characters {store.GetType().Name} allows. Shorten it, or raise the store's MaxGovernanceTextLength.");
        }
        const int joinParents = NodeResult<object>.FanOut.MaxBranches + 1;
        return store.Bounds.MaxParentsPerJob >= joinParents
            ? Task.CompletedTask
            : throw new InvalidOperationException(
                $"BackWave Agents gates a fan-out's join on its fork and up to {NodeResult<object>.FanOut.MaxBranches} branches, and " +
                $"{store.GetType().Name} allows {store.Bounds.MaxParentsPerJob} parents per job. Set its MaxParentsPerJob to {joinParents} or more.");
    }

    public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StartedAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StoppingAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StoppedAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}

/// <summary>
/// Once an hour, deletes the run and execution controls whose run is gone and the governance records past
/// <see cref="AgentsBuilder.GovernanceAuditRetention"/> that no hold keeps, records OutcomeUnknown for every
/// dispatched effect whose execution ended before it recorded the outcome, and reconciles the run summaries with the
/// runs that a node of an earlier version started, changed, or deleted without them, or whose marks a host lost when
/// it stopped. Control rows and audit records outlive their runs. A store error is logged, and the next hour tries
/// again.
/// </summary>
internal sealed class AgentCleanup(IJobStore store, TimeSpan? auditRetention, TimeProvider clock, ILogger<AgentCleanup> logger) : BackgroundService
{
    public static readonly TimeSpan Interval = TimeSpan.FromHours(1);

    /// <summary>The most run summary rows one reconcile call deletes, the most it adds, and the most it marks.</summary>
    public const int ReconcilePage = 500;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(Interval);
        try
        {
            do
            {
                if (store is IAgentControlStore controls)
                {
                    await RunAsync(() => controls.DeleteOrphanedControlsAsync(stoppingToken), AgentLog.ControlCleanupFailed, stoppingToken).ConfigureAwait(false);
                }
                if (store is IAgentRunSummaryStore summaries)
                {
                    await RunAsync(() => ReconcileRunSummariesAsync(summaries, clock, stoppingToken), AgentLog.RunSummaryReconcileFailed, stoppingToken)
                        .ConfigureAwait(false);
                }
                if (store is IGovernanceAuditStore)
                {
                    await RunAsync(() => AgentGovernance.SweepOpenDispatchesAsync(store, clock.GetUtcNow(), stoppingToken), AgentLog.DispatchSweepFailed, stoppingToken)
                        .ConfigureAwait(false);
                }
                if (store is IBudgetStore budgets)
                {
                    await RunAsync(() => AgentGovernance.ReclaimBudgetsAsync(budgets, clock.GetUtcNow(), stoppingToken), AgentLog.BudgetReclaimFailed, stoppingToken)
                        .ConfigureAwait(false);
                }
                if (store is IGovernanceAuditStore audit && auditRetention is { } retention)
                {
                    await RunAsync(() => AgentGovernance.PurgeAsync(audit, clock.GetUtcNow(), retention, stoppingToken), AgentLog.GovernancePurgeFailed, stoppingToken)
                        .ConfigureAwait(false);
                }
            }
            while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false));
        }
        catch (Exception) when (stoppingToken.IsCancellationRequested)
        {
            // Runs to completion, so a host that disposes without a stop does not log it as a failure.
        }
    }

    internal static async ValueTask<int> ReconcileRunSummariesAsync(IAgentRunSummaryStore summaries, TimeProvider clock, CancellationToken cancellationToken)
    {
        var endedBefore = clock.GetUtcNow();
        var changed = 0;
        RunSummaryReconcileResult page;
        do
        {
            page = await summaries.ReconcileRunSummariesAsync(ReconcilePage, endedBefore, cancellationToken).ConfigureAwait(false);
            changed += page.Deleted + page.Added + page.Marked;
        }
        while (page.Deleted == ReconcilePage || page.Added == ReconcilePage || page.Marked == ReconcilePage);
        return changed;
    }

    private async Task RunAsync(Func<ValueTask<int>> step, Action<ILogger, Exception> logFailure, CancellationToken stoppingToken)
    {
        try
        {
            await step().ConfigureAwait(false);
        }
        catch (Exception) when (stoppingToken.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            logFailure(logger, exception);
        }
    }
}
