using BackWave.Jobs;
using BackWave.Operations;
using BackWave.Pro.Agents;
using BackWave.Storage;
using BackWave.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging.Abstractions;

namespace BackWave.Tests.Agents;

/// <summary>A harness with every test agent registered through UseAgents.</summary>
internal sealed class AgentTestHost
{
    public static readonly TimeSpan LeaseDuration = TimeSpan.FromSeconds(30);

    /// <summary>
    /// How long a test lets pass between two refresher passes, so the second may read again a run the first
    /// refreshed: longer than <see cref="AgentRunSummaryRefresher.MinRefreshInterval"/>.
    /// </summary>
    public static readonly TimeSpan RefreshGap = AgentRunSummaryRefresher.MinRefreshInterval + TimeSpan.FromSeconds(1);

    public AgentTestHost(
        IAgentEntropy? entropy = null, int maxAttempts = 3, StoreBounds? bounds = null,
        Func<AgentSignalRequest, CancellationToken, ValueTask<bool>>? checkSignal = null, Action<AgentControlGates>? gates = null,
        TimeSpan? signalRetention = null, Action<GovernanceBuilder>? governance = null, Action<Type, AgentOptions>? agentOptions = null,
        int? maxReruns = null)
    {
        BackWaveHarness? harness = null;
        var services = new ServiceCollection()
            .AddSingleton<TimeProvider>(_ => harness!.Client.Clock)
            .AddSingleton<NodeLog>()
            .AddSingleton<SegmentProbe>()
            .AddSingleton<ManualClock>()
            .AddSingleton<EffectLedger>()
            .AddSingleton<TestPolicyEngine>()
            .AddSingleton<RerunGate>();
        if (entropy is not null)
        {
            services.AddSingleton(entropy);
        }
        services.UseAgents(agents =>
        {
            agents.CheckSignal = checkSignal;
            agents.SignalRetention = signalRetention ?? agents.SignalRetention;
            agents.MaxReruns = maxReruns ?? agents.MaxReruns;
            gates?.Invoke(agents.Controls);
            agents
                .Add<CamelAgent>(o => Configure<CamelAgent>(o.Json(CamelTestJson.Default)))
                .Add<ResearchAgent>(o => Configure<ResearchAgent>(o.Json(AgentTestJson.Default)))
                .Add<RouteAgent>(o => Configure<RouteAgent>(o.Json(AgentTestJson.Default)))
                .Add<LoopAgent>(o => Configure<LoopAgent>(o.Json(AgentTestJson.Default)))
                .Add<LoopChildAgent>(o => Configure<LoopChildAgent>(o.Json(AgentTestJson.Default)))
                .Add<BigAgent>(o => Configure<BigAgent>(o.Json(AgentTestJson.Default)))
                .Add<RefuseAgent>(o => Configure<RefuseAgent>(o.Json(AgentTestJson.Default)))
                .Add<FlipAgent>(o => Configure<FlipAgent>(o.Json(AgentTestJson.Default)))
                .Add<TooWideAgent>(o => Configure<TooWideAgent>(o.Json(AgentTestJson.Default)))
                .Add<MisroutedFanOutAgent>(o => Configure<MisroutedFanOutAgent>(o.Json(AgentTestJson.Default)))
                .Add<InvalidResultAgent>(o => Configure<InvalidResultAgent>(o.Json(AgentTestJson.Default)))
                .Add<SurveyAgent>(o => Configure<SurveyAgent>(o.Json(AgentTestJson.Default)))
                .Add<WideSurveyAgent>(o => Configure<WideSurveyAgent>(o.Json(AgentTestJson.Default)))
                .Add<WanderingSurveyAgent>(o => Configure<WanderingSurveyAgent>(o.Json(AgentTestJson.Default)))
                .Add<SleeperAgent>(o => Configure<SleeperAgent>(o.Json(AgentTestJson.Default)))
                .Add<SecondThoughtsAgent>(o => Configure<SecondThoughtsAgent>(o.Json(AgentTestJson.Default)))
                .Add<SlowSleeperAgent>(o => Configure<SlowSleeperAgent>(o.Json(AgentTestJson.Default)))
                .Add<ApproverAgent>(o => Configure<ApproverAgent>(o.Json(AgentTestJson.Default)))
                .Add<TickerAgent>(o => Configure<TickerAgent>(o.Json(AgentTestJson.Default)))
                .Add<CollectorAgent>(o => Configure<CollectorAgent>(o.Json(AgentTestJson.Default)))
                .Add<RefundAgent>(o => Configure<RefundAgent>(o.Json(AgentTestJson.Default)))
                .Add<GuardianAgent>(o => Configure<GuardianAgent>(o.Json(ChildTestJson.Default)))
                .Add<WardAgent>(o => Configure<WardAgent>(o.Json(ChildTestJson.Default)))
                .Add<RerunAgent>(o => Configure<RerunAgent>(o.Json(AgentTestJson.Default)))
                .Add<RerunGuardianAgent>(o => Configure<RerunGuardianAgent>(o.Json(AgentTestJson.Default)))
                .Add<RerunSpawnerAgent>(o => Configure<RerunSpawnerAgent>(o.Json(AgentTestJson.Default)))
                .Add<CounterAgent>(o => Configure<CounterAgent>(o.Json(SegmentTestJson.Default)))
                .Add<FanCounterAgent>(o => Configure<FanCounterAgent>(o.Json(SegmentTestJson.Default)))
                .Add<SupportIntakeGraph>(o => Configure<SupportIntakeGraph>(o.Json(GraphTestJson.Default)))
                .Add<SupportIntakeClass>(o => Configure<SupportIntakeClass>(o.Json(GraphTestJson.Default)))
                .Add<TriageFirstGraph>(o => Configure<TriageFirstGraph>(o.Json(GraphTestJson.Default)))
                .Add<DraftTwiceGraph>(o => Configure<DraftTwiceGraph>(o.Json(GraphTestJson.Default)))
                .Add<ThrowingRouteGraph>(o => Configure<ThrowingRouteGraph>(o.Json(GraphTestJson.Default)))
                .Add<IgnoredFlagGraph>(o => Configure<IgnoredFlagGraph>(o.Json(GraphTestJson.Default)))
                .Add<NullStepGraph>(o => Configure<NullStepGraph>(o.Json(GraphTestJson.Default)))
                .Add<FlakyGraph>(o => Configure<FlakyGraph>(o.Json(GraphTestJson.Default)))
                .Add<FlakyLastGraph>(o => Configure<FlakyLastGraph>(o.Json(GraphTestJson.Default)))
                .Add<ResearchParallelGraph>(o => Configure<ResearchParallelGraph>(o.Json(ParallelTestJson.Default)))
                .Add<ResearchParallelClass>(o => Configure<ResearchParallelClass>(o.Json(ParallelTestJson.Default)))
                .Add<ParallelFirstGraph>(o => Configure<ParallelFirstGraph>(o.Json(ParallelTestJson.Default)))
                .Add<OneBranchGraph>(o => Configure<OneBranchGraph>(o.Json(ParallelTestJson.Default)))
                .Add<WidestParallelGraph>(o => Configure<WidestParallelGraph>(o.Json(ParallelTestJson.Default)))
                .Add<NullJoinGraph>(o => Configure<NullJoinGraph>(o.Json(ParallelTestJson.Default)))
                .Add<NullBranchGraph>(o => Configure<NullBranchGraph>(o.Json(ParallelTestJson.Default)))
                .Add<FragmentParallelGraph>(o => Configure<FragmentParallelGraph>(o.Json(ParallelTestJson.Default)))
                .Add<UseAndInclude.DeepResearchGraph>(o => Configure<UseAndInclude.DeepResearchGraph>(o.Json(AgentTestJson.Default)))
                .Add<UseAndInclude.TriagedIntakeGraph>(o => Configure<UseAndInclude.TriagedIntakeGraph>(o.Json(GraphTestJson.Default)))
                .Add<UseAndInclude.TwiceTriagedGraph>(o => Configure<UseAndInclude.TwiceTriagedGraph>(o.Json(GraphTestJson.Default)))
                .Add<UseAndInclude.RefundDeskGraph>(o => Configure<UseAndInclude.RefundDeskGraph>(o.Json(AgentTestJson.Default)))
                .Add<UseAndInclude.GuardianDeskGraph>(o => Configure<UseAndInclude.GuardianDeskGraph>(o.Json(ChildTestJson.Default)))
                .Add<UseAndInclude.SurveyDeskGraph>(o => Configure<UseAndInclude.SurveyDeskGraph>(o.Json(AgentTestJson.Default)))
                .Add<UseAndInclude.SleeperDeskGraph>(o => Configure<UseAndInclude.SleeperDeskGraph>(o.Json(AgentTestJson.Default)))
                .Add<UseAndInclude.ShapesGraph>(o => Configure<UseAndInclude.ShapesGraph>(o.Json(GraphTestJson.Default)))
                .Add<UseAndInclude.IncludedLoopEndGraph>(o => Configure<UseAndInclude.IncludedLoopEndGraph>(o.Json(GraphTestJson.Default)))
                .Add<PressReleaseGraph>(o => Configure<PressReleaseGraph>(o.Json(GraphDurableTestJson.Default)))
                .Add<DeadlineGraph>(o => Configure<DeadlineGraph>(o.Json(GraphDurableTestJson.Default)))
                .Add<PatientGraph>(o => Configure<PatientGraph>(o.Json(GraphDurableTestJson.Default)))
                .Add<BadFoldGraph>(o => Configure<BadFoldGraph>(o.Json(GraphDurableTestJson.Default)))
                .Add<FollowUpGraph>(o => Configure<FollowUpGraph>(o.Json(GraphDurableTestJson.Default)))
                .Add<SnoozeGraph>(o => Configure<SnoozeGraph>(o.Json(GraphDurableTestJson.Default)))
                .Add<RefundProposalGraph>(o => Configure<RefundProposalGraph>(o.Json(GraphDurableTestJson.Default)))
                .Add<RefundDeskGraph>(o => Configure<RefundDeskGraph>(o.Json(GraphDurableTestJson.Default)))
                .Add<ReviewedRefundGraph>(o => Configure<ReviewedRefundGraph>(o.Json(GraphDurableTestJson.Default)))
                .Add<WardDeskGraph>(o => Configure<WardDeskGraph>(o.Json(GraphDurableTestJson.Default)))
                .Add<BadFactoryGraph>(o => Configure<BadFactoryGraph>(o.Json(GraphDurableTestJson.Default)))
                .Add<ReviewedResearchGraph>(o => Configure<ReviewedResearchGraph>(o.Json(GraphDurableTestJson.Default)))
                .Add<FundedResearchGraph>(o => Configure<FundedResearchGraph>(o.Json(GraphDurableTestJson.Default)))
                .Add<CountingRouteGraph>(o => Configure<CountingRouteGraph>(o.Json(GraphTestJson.Default)))
                .Add<TallyingRouteGraph>(o => Configure<TallyingRouteGraph>(o.Json(GraphTestJson.Default)))
                .Add<CountingStartGraph>(o => Configure<CountingStartGraph>(o.Json(GraphTestJson.Default)))
                .Add<InPlaceRouteGraph>(o => Configure<InPlaceRouteGraph>(o.Json(GraphTestJson.Default)))
                .Add<CountingReasonGraph>(o => Configure<CountingReasonGraph>(o.Json(GraphTestJson.Default)))
                .Add<InPlaceStartGraph>(o => Configure<InPlaceStartGraph>(o.Json(GraphTestJson.Default)))
                .Add<PlainChildGraph>(o => Configure<PlainChildGraph>(o.Json(GraphTestJson.Default)))
                .Add<InPlaceChildEndGraph>(o => Configure<InPlaceChildEndGraph>(o.Json(GraphDurableTestJson.Default)))
                .Add<SharedListFoldGraph>(o => Configure<SharedListFoldGraph>(o.Json(GraphDurableTestJson.Default)))
                .Add<SharedListChildGraph>(o => Configure<SharedListChildGraph>(o.Json(GraphDurableTestJson.Default)))
                .Add<CountingFoldGraph>(o => Configure<CountingFoldGraph>(o.Json(GraphDurableTestJson.Default)))
                .Add<InPlaceFoldGraph>(o => Configure<InPlaceFoldGraph>(o.Json(GraphTwiceTestJson.Default)))
                .Add<CountingEffectGraph>(o => Configure<CountingEffectGraph>(o.Json(GraphDurableTestJson.Default)))
                .Add<CountingChildGraph>(o => Configure<CountingChildGraph>(o.Json(GraphDurableTestJson.Default)))
                .Add<FragmentCountingRouteGraph>(o => Configure<FragmentCountingRouteGraph>(o.Json(GraphTestJson.Default)))
                .Add<FragmentCountingFoldGraph>(o => Configure<FragmentCountingFoldGraph>(o.Json(GraphDurableTestJson.Default)))
                .Add<CountingBeforeParallelGraph>(o => Configure<CountingBeforeParallelGraph>(o.Json(ParallelTestJson.Default)))
                .Add<CountingAfterParallelGraph>(o => Configure<CountingAfterParallelGraph>(o.Json(ParallelTestJson.Default)))
                .Add<CountingUntilGraph>(o => Configure<CountingUntilGraph>(o.Json(Repeating.RepeatTestJson.Default)))
                .Add<TallyingUntilGraph>(o => Configure<TallyingUntilGraph>(o.Json(Repeating.RepeatTestJson.Default)))
                .Add<ShiftAgent>(o => Configure<ShiftAgent>(o.Json(AgentTestJson.Default)))
                .Add<Repeating.ResearchLoopGraph>(o => Configure<Repeating.ResearchLoopGraph>(o.Json(Repeating.RepeatTestJson.Default)))
                .Add<Repeating.ShipmentWatchGraph>(o => Configure<Repeating.ShipmentWatchGraph>(o.Json(Repeating.RepeatTestJson.Default)))
                .Add<Repeating.RevisionLoopGraph>(o => Configure<Repeating.RevisionLoopGraph>(o.Json(GraphDurableTestJson.Default)))
                .Add<Repeating.RefundLoopGraph>(o => Configure<Repeating.RefundLoopGraph>(o.Json(GraphDurableTestJson.Default)))
                .Add<Repeating.ChildLoopGraph>(o => Configure<Repeating.ChildLoopGraph>(o.Json(GraphDurableTestJson.Default)))
                .Add<Repeating.ParallelLoopGraph>(o => Configure<Repeating.ParallelLoopGraph>(o.Json(ParallelTestJson.Default)))
                .Add<Repeating.FlakyLoopGraph>(o => Configure<Repeating.FlakyLoopGraph>(o.Json(Repeating.RepeatTestJson.Default)))
                .Add<Repeating.NestedLoopGraph>(o => Configure<Repeating.NestedLoopGraph>(o.Json(Repeating.RepeatTestJson.Default)))
                .Add<Repeating.FragmentLoopGraph>(o => Configure<Repeating.FragmentLoopGraph>(o.Json(Repeating.RepeatTestJson.Default)))
                .UseGovernance(governance ?? DefaultGovernance);

            void Configure<TAgent>(AgentOptions options) => agentOptions?.Invoke(typeof(TAgent), options);
        });
        services.RemoveAll<HarnessPass>();
        Services = services.BuildServiceProvider();
        Registry = new JobRegistry(Services.GetServices<JobRegistration>());
        Harness = harness = new BackWaveHarness(Registry, Services, new BackWaveHarnessOptions
        {
            RetryPolicy = new Core.RetryPolicy { MaxAttempts = maxAttempts },
            Bounds = bounds,
        });
        Agents = Harness.Client.Agents(Services);
        Ledger.Audit = Harness.Store;
    }

    /// <summary>
    /// The refund and mail effects with their test handlers, a policy that allows a refund of up to 100, and a
    /// policy that allows every mail.
    /// </summary>
    public static void DefaultGovernance(GovernanceBuilder governance) => governance
        .Effect<IssueRefund, RefundReceipt, RefundHandler>()
        .Effect<SendMail, MailReceipt, MailHandler>()
        .Policy<IssueRefund>("refund-limit", r => r.Effect.Amount <= 100m ? PolicyDecision.Allow : PolicyDecision.Deny($"a refund of {r.Effect.Amount} is over 100"))
        .Policy<SendMail>("any-mail", _ => PolicyDecision.Allow);

    public IServiceProvider Services { get; }

    public JobRegistry Registry { get; }

    public BackWaveHarness Harness { get; }

    public IAgentClient Agents { get; }

    public NodeLog Log => Services.GetRequiredService<NodeLog>();

    public SegmentProbe Probe => Services.GetRequiredService<SegmentProbe>();

    /// <summary>The external system the test effects dispatch to.</summary>
    public EffectLedger Ledger => Services.GetRequiredService<EffectLedger>();

    /// <summary>The external policy engine, when a test's governance sets it.</summary>
    public TestPolicyEngine Engine => Services.GetRequiredService<TestPolicyEngine>();

    /// <summary>What the rerun test agent's work does on each call.</summary>
    public RerunGate Gate => Services.GetRequiredService<RerunGate>();

    /// <summary>The agent controls of this host, through an operator on its store and clock.</summary>
    public AgentOperator Operator => new BackWaveOperator(Harness.Store, Harness.Client.Clock).Agents(Services);

    public AgentMonitor Monitor => Harness.Monitor.Agents(Services);

    /// <summary>A monitor of this host's runs that reads them through <paramref name="store"/>.</summary>
    public AgentMonitor MonitorOver(IJobStore store) => new(store, Services.GetRequiredService<AgentCatalog>(), Harness.Client.Clock);

    public AgentRunSummaryRefresher Refresher => _refresher ??= RefresherOver(Harness.Store);

    /// <summary>A refresher of this host's runs that reads and writes them through <paramref name="store"/>.</summary>
    public AgentRunSummaryRefresher RefresherOver(IJobStore store)
        => new(store, Services.GetRequiredService<AgentCatalog>(), Harness.Client.Clock, NullLogger.Instance);

    private AgentRunSummaryRefresher? _refresher;

    public ValueTask RefreshAsync() => Refresher.PassAsync(CancellationToken.None);

    /// <summary>Every gate of the agent controls allows every request.</summary>
    public static void AllowEverything(AgentControlGates gates)
    {
        gates.AuthorizeCancel = gates.AuthorizeQuarantine = gates.AuthorizeDisable = gates.AuthorizeDrain =
            gates.AuthorizeRevoke = gates.AuthorizeRelease = gates.AuthorizeRerun = gates.AuthorizeView = (_, _) => ValueTask.FromResult(true);
    }

    /// <summary>Runs everything due now and everything a retry or a lease expiry makes due in the next hour.</summary>
    public Task DrainAsync() => Harness.AdvanceAsync(TimeSpan.FromHours(1));

    /// <summary>
    /// Claims the run's due slot as another worker and runs one attempt of it to the end of its handler,
    /// without reporting the outcome: the worker that would report it was killed, or it lost its lease.
    /// </summary>
    public async Task<OrphanAttempt> RunAttemptWithoutOutcomeAsync(
        string workerId, TimeProvider? clock = null, Func<JobRecord, Task>? afterClaim = null, IJobStore? store = null,
        DateTimeOffset? claimAt = null, IServiceProvider? services = null, CancellationToken cancellationToken = default)
    {
        var claimed = await Harness.Store.ClaimAsync(
            new ClaimRequest(workerId, ["default"], 1, LeaseDuration, claimAt ?? Harness.Now));
        var job = Assert.Single(claimed);
        if (afterClaim is not null)
        {
            await afterClaim(job);
        }
        var registration = Registry.Registrations.Single(r => r.WireName == job.WireName);
        var context = new JobContext
        {
            JobId = job.JobId,
            Attempt = job.Attempt,
            DependencyResolver = new StoreDependencyResolver(Harness.Store),
            Payload = job.Payload,
            Registry = Registry,
            RunningWireName = job.WireName,
            Store = store ?? Harness.Store,
            Clock = clock ?? Harness.Client.Clock,
            WorkflowId = job.WorkflowId,
        };
        using (var scope = (services ?? Services).CreateScope())
        {
            await registration.Execute(scope.ServiceProvider, registration.Deserialize(job.Payload), context, cancellationToken);
        }
        return new OrphanAttempt(job, workerId, context.BufferedOutput ?? ReadOnlyMemory<byte>.Empty);
    }

    public async Task<IReadOnlyList<JobRecord>> SlotsAsync(Guid runId)
        => (await Harness.Store.GetWorkflowAsync(runId))!.Members;
}

internal sealed record OrphanAttempt(JobRecord Job, string WorkerId, ReadOnlyMemory<byte> Output);

/// <summary>Fixed run identities, so a test can predict a run's addresses.</summary>
internal sealed class FixedEntropy : IAgentEntropy
{
    public Guid RunId { get; } = Guid.Parse("0193a1b2-0000-7000-8000-000000000001");

    public Guid RootSlotId { get; } = Guid.Parse("0193a1b2-0000-7000-8000-000000000002");

    public byte[] RunKey { get; } = [.. Enumerable.Range(1, 32).Select(i => (byte)i)];

    public Guid SignalId { get; } = Guid.Parse("0193a1b2-0000-7000-8000-000000000003");

    public Guid NewRunId() => RunId;

    public Guid NewRootSlotId() => RootSlotId;

    public byte[] NewRunKey() => RunKey;

    public Guid NewSignalId() => SignalId;
}

/// <summary>A clock that moves only when a test or a node moves it.</summary>
public sealed class ManualClock : TimeProvider
{
    public DateTimeOffset Now { get; set; }

    public void Advance(TimeSpan by) => Now += by;

    public override DateTimeOffset GetUtcNow() => Now;

    public override long TimestampFrequency => TimeSpan.TicksPerSecond;

    public override long GetTimestamp() => Now.UtcTicks;
}
