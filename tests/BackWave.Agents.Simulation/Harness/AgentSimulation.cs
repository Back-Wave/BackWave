using System.Globalization;
using System.Text.Json;
using BackWave.Agents.Simulation.Agents;
using BackWave.Agents.Simulation.Invariants;
using BackWave.Agents.Simulation.Plan;
using BackWave.Core;
using BackWave.Driver;
using BackWave.Jobs;
using BackWave.Monitor;
using BackWave.Operations;
using BackWave.Pro.Agents;
using BackWave.Storage;
using BackWave.Storage.InMemory;
using BackWave.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using DeterministicRandom = BackWave.Tests.Simulation.DeterministicRandom;

namespace BackWave.Agents.Simulation.Harness;

/// <summary>
/// One simulated deployment: K nodes, each a <see cref="NodeDriver"/> and a <see cref="DeterministicPump"/>,
/// a client, and an operator, all on one in-memory store, driven by one event queue on a virtual clock.
/// Every step runs the due events, heartbeats the nodes on the lease tick, pumps the nodes until no claim or
/// write is left at that instant, checks that every handler still running is parked on the harness, and
/// checks the run invariants against what an observer reads from the store.
/// At the horizon the settle phase takes no more faults, brings every node back, ends the open drains, disables,
/// and quarantines, and runs to quiescence.
/// </summary>
internal sealed class AgentSimulation : IDisposable
{
    public static readonly TimeSpan LeaseDuration = TimeSpan.FromSeconds(30);

    public static readonly TimeSpan CollectPatience = TimeSpan.FromSeconds(90);

    private static readonly DateTimeOffset Start = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
    private static readonly TimeSpan HeartbeatInterval = LeaseDuration / 3;

    /// <summary>Store activity this far out is a wait with no deadline, not work the loop runs to.</summary>
    private static readonly TimeSpan Never = TimeSpan.FromDays(30);

    private const int StepCap = 20_000;
    private const int RoundCap = 64;

    private readonly AgentScenario _scenario;
    private readonly FaultSource _faults;
    private readonly SabotageStore _store;
    private readonly SimEntropy _entropy;
    private readonly ServiceProvider _services;
    private readonly JobRegistry _registry;
    private readonly SimClock _clock;
    private readonly SimNode[] _nodes;
    private readonly IAgentClient _client;
    private readonly AgentOperator _operator;
    private readonly PriorityQueue<SimEvent, (DateTimeOffset At, long Sequence)> _events = new();
    private readonly List<HandlerRecord> _handlers = [];
    private readonly Dictionary<Guid, string> _paths = [];
    private readonly Dictionary<(Guid JobId, int Attempt), SlotKind> _kinds = [];
    private readonly Dictionary<Guid, string> _controlLabels = [];
    private readonly List<RealizedCrash> _crashes = [];
    private readonly Dictionary<ControlFault, Guid> _openControls = [];
    private readonly RunInvariants _invariants;
    private readonly AgentRunSummaryRefresher _refresher;
    private readonly WalkAgreement _walks;
    private readonly bool _refreshEachStep;
    private readonly DeterministicRandom? _purges;
    private long _sequence;
    private bool _settling;
    private Violation? _violation;

    private AgentSimulation(AgentScenario scenario, FaultSource faults, Sabotage sabotage, bool keepTrace, bool refreshEachStep, bool purges)
    {
        _refreshEachStep = refreshEachStep;
        _purges = purges ? new DeterministicRandom(scenario.Seed ^ PurgeStreamSalt) : null;
        _scenario = scenario;
        _faults = faults;
        Trace = new SimTrace(Start, keepTrace);
        _clock = new SimClock(this);
        _store = new SabotageStore(new InMemoryJobStore(), sabotage);
        _entropy = new SimEntropy(scenario.Seed);
        _invariants = NewInvariants(slotId => _paths.GetValueOrDefault(slotId) ?? slotId.ToString("N"));

        var services = new ServiceCollection()
            .AddSingleton(this)
            .AddSingleton(_entropy)
            .AddSingleton<IAgentEntropy>(_entropy)
            .AddSingleton<ScriptedCalls>()
            .AddSingleton<RunLedger>();
        void Options(AgentOptions options)
        {
            options.Json(SimJson.Default);
            if (scenario.NodesPerSegment is { } nodes)
            {
                options.Limits(limits => limits.NodesPerSegment = nodes);
            }
        }
        services.UseAgents(agents =>
        {
            var gates = agents.Controls;
            gates.AuthorizeCancel = gates.AuthorizeQuarantine = gates.AuthorizeDisable = gates.AuthorizeDrain =
                gates.AuthorizeRevoke = gates.AuthorizeRelease = gates.AuthorizeView = gates.AuthorizeViewRuns = (_, _) => ValueTask.FromResult(true);
            agents
                .Add<LoopAgent>(Options)
                .Add<FanAgent>(Options)
                .Add<CollectAgent>(Options)
                .Add<ForeignAwaitAgent>(Options)
                .Add<RandomStateAgent>(Options)
                .Add<GraphAgent>(Options)
                .Add<LoopGraphAgent>(Options);
        });
        _services = services.BuildServiceProvider();
        _registry = new JobRegistry(_services.GetServices<JobRegistration>());

        _nodes = [.. Enumerable.Range(0, scenario.Nodes).Select(index => new SimNode(index))];
        var client = new SimProcess("client", null);
        _client = new BackWaveClient(new FaultingAgentStore(_store, client, this), _registry, _clock).Agents(_services);
        var @operator = new SimProcess("operator", null);
        _operator = new BackWaveOperator(new FaultingAgentStore(_store, @operator, this), _clock).Agents(_services);
        _refresher = new AgentRunSummaryRefresher(_store, _services.GetRequiredService<AgentCatalog>(), _clock, NullLogger.Instance);
        _walks = new WalkAgreement(_refresher);
    }

    public DateTimeOffset Now { get; private set; } = Start;

    /// <summary>A fresh set of the run invariants, with the loop's never and <paramref name="pathOf"/> naming slots.</summary>
    public static RunInvariants NewInvariants(Func<Guid, string> pathOf) => new(Start + Never, pathOf);

    public SimTrace Trace { get; }

    public SimRecord Record { get; } = new();

    public static Task<SimResult> ReplayAsync(
        AgentFaultPlan plan, Sabotage sabotage = Sabotage.None, bool keepTrace = false, bool refreshEachStep = false)
        => RunAsync(plan.Scenario, FaultSource.Replay(plan), sabotage, keepTrace, refreshEachStep, purges: false);

    public static Task<SimResult> GenerateAsync(AgentScenario scenario, Sabotage sabotage = Sabotage.None, bool keepTrace = false)
        => RunAsync(scenario, FaultSource.Generate(scenario), sabotage, keepTrace, refreshEachStep: false, purges: false);

    public static Task<SimResult> CheckWalksUnderPurgesAsync(AgentScenario scenario)
        => RunAsync(scenario, FaultSource.Generate(scenario), Sabotage.None, keepTrace: false, refreshEachStep: true, purges: true);

    /// <summary>
    /// The smallest part of <paramref name="plan"/>'s Fault Map that ddmin finds still trips the invariant of
    /// <paramref name="violation"/> at the same subject under <paramref name="sabotage"/>, as the realized plan of its replay.
    /// </summary>
    public static async Task<AgentFaultPlan> MinimizeAsync(AgentFaultPlan plan, Sabotage sabotage, Violation violation, int budget)
    {
        var minimal = await Minimizer.MinimizeAsync(
            plan.FaultMap,
            async candidate => (await ReplayAsync(plan with { FaultMap = candidate }, sabotage)).Violation is { } found
                && found.Invariant == violation.Invariant && found.Subject == violation.Subject,
            budget);
        return (await ReplayAsync(plan with { FaultMap = minimal }, sabotage)).Realized;
    }

    // Off the caller's synchronization context, so every continuation of a handler runs inline when the
    // harness completes the call or gate it waits on. The invariant culture keeps the trace's text the same
    // on every machine.
    private static Task<SimResult> RunAsync(
        AgentScenario scenario, FaultSource faults, Sabotage sabotage, bool keepTrace, bool refreshEachStep, bool purges)
        => Task.Run(async () =>
        {
            CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
            using var simulation = new AgentSimulation(scenario, faults, sabotage, keepTrace, refreshEachStep, purges);
            return await simulation.RunAsync();
        });

    public void Dispose()
    {
        Trace.Dispose();
        _services.Dispose();
    }

    private async Task<SimResult> RunAsync()
    {
        foreach (var node in _nodes)
        {
            StartNode(node);
        }
        Schedule(Start, new SimEvent.StartRuns());
        foreach (var entry in _faults.Timeline)
        {
            switch (entry)
            {
                case SignalFault signal:
                    Schedule(Start + signal.At, new SimEvent.Inject(signal));
                    break;
                case ControlFault control:
                    Schedule(Start + control.At, new SimEvent.Inject(control));
                    break;
                case JoinCancelFault cancel:
                    Schedule(Start + cancel.At, new SimEvent.Inject(cancel));
                    break;
                case RestartFault restart:
                    Schedule(Start + restart.At, new SimEvent.Restart(restart.Node, restart));
                    break;
                case CleanupFault cleanup:
                    Schedule(Start + cleanup.At, new SimEvent.Inject(cleanup));
                    break;
            }
        }
        Schedule(Start + _scenario.Horizon, new SimEvent.Settle());

        var steps = 0;
        while (_violation is null && NextInstant() is { } next)
        {
            if (++steps > StepCap)
            {
                Violate(new Finding(InvariantId.RunawayEventLoop, "loop", $"no quiescence after {StepCap} steps"));
                break;
            }
            Now = next;
            await ProcessEventsAsync();
            await HeartbeatAsync(steps);
            await PumpAsync(steps);
            GuardParked();
            await PurgeAsync();
            if (_violation is null && RunsStayWhole && _invariants.After(await ObserveAsync(), Record) is { } finding)
            {
                Violate(finding);
            }
            if (_violation is null && await WalksAgreeAsync() is { } disagreement)
            {
                Violate(disagreement);
            }
            if (_violation is null && _refreshEachStep)
            {
                await RefreshSummariesAsync();
            }
        }
        foreach (var unused in _faults.Unused)
        {
            _faults.Vetoes.Add($"{unused.Key}: the run never reached it");
        }

        if (!RunsStayWhole)
        {
            return new SimResult(
                new AgentFaultPlan(_scenario, [.. _faults.Realized]), Trace.Hash(), steps, _violation, _faults.Vetoes, [], [.. Trace.Tail], Trace.All)
            {
                Crashes = _crashes,
                Record = Record,
            };
        }
        var observer = new BackWaveClient(_store, _registry, _clock).Agents(_services);
        var runs = new List<AgentRun?>();
        var waitingSince = new Dictionary<Guid, DateTimeOffset?>();
        foreach (var (runId, index) in _entropy.Runs.Select((runId, index) => (runId, index)))
        {
            try
            {
                runs.Add(await observer.GetRunAsync(runId));
                waitingSince[runId] = await WaitingSinceAsync(runId);
            }
            catch (Exception exception)
            {
                runs.Add(null);
                Violate(new Finding(InvariantId.UnexpectedException, $"r{index}", $"the observer's read of r{index} threw {exception}"));
            }
        }
        if (_violation is null && _invariants.Quiescent(await ObserveAsync(), runs, Record) is { } stuck)
        {
            Violate(stuck);
        }
        try
        {
            if (_violation is null && await SlotsAgreeAsync(runs) is { } disagreement)
            {
                Violate(disagreement);
            }
        }
        catch (Exception exception)
        {
            Violate(new Finding(InvariantId.UnexpectedException, "monitor", $"the monitor's slot read threw {exception}"));
        }
        var final = await ObserveAsync();
        var atQuiescence = await SummariesAsync();
        var summaries = await SummariesAfterTheStaleWindowAsync(observer);
        return new SimResult(
            new AgentFaultPlan(_scenario, [.. _faults.Realized]), Trace.Hash(), steps, _violation, _faults.Vetoes, runs, [.. Trace.Tail], Trace.All)
        {
            Crashes = _crashes,
            Final = final,
            Record = Record,
            SummariesAtQuiescence = atQuiescence,
            WaitingSinceAtQuiescence = waitingSince,
            Summaries = summaries,
        };
    }

    private async Task RefreshSummariesAsync()
    {
        try
        {
            await _refresher.PassAsync(CancellationToken.None);
        }
        catch (Exception exception)
        {
            Violate(new Finding(InvariantId.UnexpectedException, "refresher", $"the run summary refresher's pass threw {exception}"));
        }
    }

    private const ulong PurgeStreamSalt = 0x9E7B_0000_0000_0000UL;

    private static readonly TimeSpan PurgeRetention = AgentRunSummaryRefresher.MinRefreshInterval * 10;

    private bool RunsStayWhole => _purges is null;

    private async Task PurgeAsync()
    {
        if (_purges is not { } random || random.Next(3) != 0)
        {
            return;
        }
        var stateClass = random.Next(2) == 0 ? TerminalStateClass.SucceededOrCancelled : TerminalStateClass.DeadLetteredOrQuarantined;
        var maxJobs = 1 + random.Next(4);
        try
        {
            Trace.Line(Now, $"purge {stateClass} up to {maxJobs} deleted {await _store.PurgeTerminalAsync(stateClass, Now - PurgeRetention, maxJobs)}");
        }
        catch (Exception exception)
        {
            Violate(new Finding(InvariantId.UnexpectedException, "purge", $"the purge threw {exception}"));
        }
    }

    private async Task<Finding?> WalksAgreeAsync()
    {
        try
        {
            var controls = await AgentControlSnapshot.For(_store).ReadAsync(_clock, fresh: true, CancellationToken.None);
            return await _walks.CheckAsync(_entropy.Runs, controls.Active, Now);
        }
        catch (Exception exception)
        {
            return new Finding(InvariantId.UnexpectedException, "refresher", $"a read of the run summaries from their walk starts threw {exception}");
        }
    }

    private async Task<IReadOnlyDictionary<Guid, RunSummaryValues>> SummariesAfterTheStaleWindowAsync(IAgentClient observer)
    {
        Now += AgentRunSummaryRefresher.StaleAfter + TimeSpan.FromSeconds(1);
        await RefreshSummariesAsync();
        var summaries = await SummariesAsync();
        foreach (var (runId, index) in _entropy.Runs.Select((runId, index) => (runId, index)))
        {
            try
            {
                if (_violation is null
                    && await observer.GetRunAsync(runId) is { } run
                    && SummaryAgreement.Check(index, run, await WaitingSinceAsync(runId), summaries.GetValueOrDefault(runId)) is { } finding)
                {
                    Violate(finding);
                }
            }
            catch (Exception exception)
            {
                Violate(new Finding(InvariantId.UnexpectedException, $"r{index}", $"the observer's read of r{index} after the stale window threw {exception}"));
            }
        }
        return summaries;
    }

    private async Task<DateTimeOffset?> WaitingSinceAsync(Guid runId)
    {
        if (await RunSegments.ReadAsync(_store, runId, CancellationToken.None) is not { } run)
        {
            return null;
        }
        var startNode = _services.GetRequiredService<AgentCatalog>().Find(run.Seed.Definition).Definition.StartNode;
        var controls = await AgentControlSnapshot.For(_store).ReadAsync(_clock, fresh: false, CancellationToken.None);
        return AgentRuns.Project(run.Seed, startNode, run.RootId, run.Slots, Now, controls.Active).WaitingSince;
    }

    private async Task<IReadOnlyDictionary<Guid, RunSummaryValues>> SummariesAsync()
    {
        var summaries = new Dictionary<Guid, RunSummaryValues>();
        RunSummaryCursor? after = null;
        while (await ((IAgentRunSummaryStore)_store).ListRunSummariesAsync(new RunSummaryQuery { After = after, Limit = 200 }) is { Count: > 0 } page)
        {
            foreach (var row in page)
            {
                summaries[row.Summary.RunId] = row.Summary;
            }
            after = new RunSummaryCursor(page[^1].Summary.StartedAt, page[^1].Summary.RunId);
        }
        return summaries;
    }

    private async Task<Finding?> SlotsAgreeAsync(IReadOnlyList<AgentRun?> runs)
    {
        var monitor = new BackWaveMonitor(_store).Agents(_services);
        foreach (var view in (await ObserveAsync()).Runs)
        {
            var listed = new List<AgentSlotView>();
            foreach (var segment in runs[view.Index]!.Segments)
            {
                for (var page = await monitor.ListSlotsAsync(view.RunId, new AgentSlotQuery { Segment = segment, Limit = 7 }); page is not null;)
                {
                    listed.AddRange(page.Slots);
                    page = page.Next is { } next
                        ? await monitor.ListSlotsAsync(view.RunId, new AgentSlotQuery { Segment = segment, After = next, Limit = 7 })
                        : null;
                }
            }
            if (SlotAgreement.Check(view, runs[view.Index]!, listed) is { } finding)
            {
                return finding;
            }
        }
        return null;
    }

    // What an observer reads from the shared store, past every process's wrapper.
    private async Task<Snapshot> ObserveAsync()
    {
        var catalog = _services.GetRequiredService<AgentCatalog>();
        var runs = new List<RunView>();
        foreach (var (runId, index) in _entropy.Runs.Select((runId, index) => (runId, index)))
        {
            var (_, seed) = AgentRuns.Root((await _store.GetWorkflowAsync(runId))!)!.Value;
            var segments = new List<Guid>();
            var slots = new Dictionary<Guid, RunSlot>();
            var outputs = new Dictionary<Guid, ReadOnlyMemory<byte>>();
            var states = new Dictionary<(Guid, string), ReadOnlyMemory<byte>?>();
            var holds = new List<RunHold>();
            var signals = new List<InboxSignal>();
            for (var segment = runId; await _store.GetWorkflowAsync(segment) is { } graph; segment = RunSegments.Next(segment))
            {
                segments.Add(segment);
                foreach (var member in graph.Members.Where(m => m.WireName == AgentSlot.WireName))
                {
                    var payload = JsonSerializer.Deserialize(member.Payload.Span, AgentJson.Default.AgentSlot)!;
                    var raw = member.State == JobState.Succeeded ? await _store.GetJobOutputAsync(member.JobId) : null;
                    var output = RunInvariants.Decode(raw);
                    var continued = payload.Continues is { } continues ? RunInvariants.Decode(await _store.GetStateBlobAsync(segment, continues.Bytes)) : null;
                    slots[member.JobId] = new RunSlot(member, payload, output, continued);
                    if (raw is { } bytes)
                    {
                        outputs[member.JobId] = bytes;
                    }
                    var statesAt = output is SlotOutput.RolledOver rolled ? rolled.Segment : segment;
                    foreach (var address in RunView.StatesOf(output))
                    {
                        states[(statesAt, RunInvariants.Hex(address))] = await _store.GetStateBlobAsync(statesAt, address.Bytes);
                    }
                }
                holds.AddRange(await _store.ListHoldsAsync(segment));
                signals.AddRange(await _store.ListSignalsAsync(segment));
            }
            runs.Add(new RunView(index, runId, segments, seed, catalog.Find(seed.Definition).Definition.StartNode, slots, outputs, states, holds, signals));
        }
        return new Snapshot(Now, runs);
    }

    private async Task StartRunsAsync()
    {
        foreach (var (start, index) in _scenario.Runs.Select((start, index) => (start, index)))
        {
            var options = new AgentStartOptions
            {
                Attributes = ScopeAttributes.Empty.With(TeamKey, TeamOf(index)), Principal = $"user-{index}", Subject = $"case-{index}",
            };
            var runId = start.Agent switch
            {
                SimAgentKind.Loop => await _client.StartAsync<LoopAgent, LoopState>(new LoopState(0, start.Size, []), options),
                SimAgentKind.FanOut => await _client.StartAsync<FanAgent, FanState>(new FanState(start.Size, null, 0, []), options),
                SimAgentKind.CollectWithDeadline => await _client.StartAsync<CollectAgent, CollectState>(
                    new CollectState([], start.Size, (int)CollectPatience.TotalSeconds, false), options),
                SimAgentKind.CollectWithoutDeadline => await _client.StartAsync<CollectAgent, CollectState>(new CollectState([], start.Size, null, false), options),
                SimAgentKind.ForeignAwait => await _client.StartAsync<ForeignAwaitAgent, RogueState>(new RogueState("start"), options),
                SimAgentKind.RandomState => await _client.StartAsync<RandomStateAgent, RogueState>(new RogueState("start"), options),
                SimAgentKind.Graph => await _client.StartAsync<GraphAgent, LoopState>(new LoopState(0, start.Size, []), options),
                SimAgentKind.LoopGraph => await _client.StartAsync<LoopGraphAgent, LoopState>(new LoopState(0, start.Size, []), options),
                _ => throw new ArgumentOutOfRangeException(nameof(start), start.Agent, null),
            };
            _paths[_entropy.Roots[index]] = $"r{index}";
            Trace.Line(Now, $"client started r{index} {start.Agent} as {runId:N}");
        }
    }

    // The next instant anything happens: a queued event, store activity short of Never, or, while a live node
    // has a handler in flight, its next lease tick. Null is quiescence; before the horizon the settle event
    // is always queued.
    private DateTimeOffset? NextInstant()
    {
        DateTimeOffset? next = _events.TryPeek(out _, out var queued) ? queued.At : null;
        if (_store.Truth.NextActivityAfter(Now) is { } activity && activity < Start + Never && (next is null || activity < next))
        {
            next = activity;
        }
        if (_nodes.Any(node => node.Process.Status == ProcessStatus.Alive && node.Pump.HasWorkInFlight))
        {
            var tick = Start + TimeSpan.FromTicks(((Now - Start).Ticks / HeartbeatInterval.Ticks + 1) * HeartbeatInterval.Ticks);
            if (next is null || tick < next)
            {
                next = tick;
            }
        }
        return next;
    }

    private async Task ProcessEventsAsync()
    {
        while (_violation is null && _events.TryPeek(out var next, out var at) && at.At <= Now)
        {
            _events.Dequeue();
            try
            {
                await HandleAsync(next);
            }
            catch (Exception exception)
            {
                Violate(new Finding(InvariantId.UnexpectedException, next.GetType().Name, $"{next} threw {exception}"));
            }
        }
    }

    private async Task HandleAsync(SimEvent next)
    {
        switch (next)
        {
            case SimEvent.CallDone done when !done.Waiter.Completion.Task.IsCompleted:
                var process = done.Waiter.Handler.Process;
                if (process.Status == ProcessStatus.Zombie)
                {
                    process.Deferred.Add(() => Complete(done.Waiter, done.Value));
                }
                else if (process.Status == ProcessStatus.Alive)
                {
                    Complete(done.Waiter, done.Value);
                }
                break;
            case SimEvent.Resume resume:
                Resume(resume.Process);
                break;
            case SimEvent.Restart restart when _nodes[restart.Node].Process.Status == ProcessStatus.Dead:
                StartNode(_nodes[restart.Node]);
                break;
            case SimEvent.Restart { Entry: { } entry }:
                _faults.Veto(entry, "the node is not dead");
                break;
            case SimEvent.Inject { Entry: SignalFault signal }:
                var result = await _client.SignalAsync(_entropy.Runs[signal.Run], new Answer(signal.Payload), signal.DedupeKey);
                Record.Signals.Add(new SignalFact(signal.Run, WaitKeyOf<Answer>(), signal.DedupeKey, result, Now, Trace.Count));
                Trace.Line(Now, $"client signal r{signal.Run} {signal.DedupeKey} = {result}");
                break;
            case SimEvent.Inject { Entry: ControlFault control }:
                await ApplyAsync(control);
                break;
            case SimEvent.Inject { Entry: JoinCancelFault cancel }:
                await CancelJoinAsync(cancel);
                break;
            case SimEvent.Inject { Entry: CleanupFault }:
                Trace.Line(Now, $"cleanup deleted {await ((IAgentControlStore)_store).DeleteOrphanedControlsAsync()} control(s)");
                break;
            case SimEvent.EndControl end:
                await EndAsync(end.Control);
                break;
            case SimEvent.StartRuns:
                await StartRunsAsync();
                break;
            case SimEvent.Settle:
                await SettleAsync();
                break;
        }
    }

    /// <summary>The scope attribute every run starts with: its team, which it shares with every other run of its parity.</summary>
    private const string TeamKey = "team";

    private static string TeamOf(int run) => run % 2 == 0 ? "even" : "odd";

    private static string WaitKeyOf<TSignal>()
        where TSignal : IAgentSignal => TSignal.SignalName;

    private void Complete(Waiter waiter, int value)
    {
        Trace.Line(Now, $"{waiter.Handler} {waiter.What} done");
        waiter.Completion.TrySetResult(value);
    }

    private async Task ApplyAsync(ControlFault control)
    {
        var runId = _entropy.Runs[control.Run];
        Guid? execution = null;
        if (control.Scope == SimControlScope.Execution)
        {
            var pending = (await _client.GetRunAsync(runId))?.Pending.OrderBy(p => p.ExecutionId).ToList() ?? [];
            if (pending.Count == 0)
            {
                _faults.Veto(control, "the run has no pending execution");
                return;
            }
            execution = pending[control.Target % pending.Count].ExecutionId;
        }
        else if (control.Scope == SimControlScope.Branch)
        {
            if ((await _client.GetRunAsync(runId))?.Pending.FirstOrDefault(p => p.Node == nameof(FanAgent.Plan)) is not { } plan)
            {
                _faults.Veto(control, "the run has no pending start node");
                return;
            }
            var planSuccessor = LineageIds.Derive(plan.ExecutionId, LineageIds.Next);
            var rollsOverAfterPlan = _scenario.NodesPerSegment == 1;
            var fork = rollsOverAfterPlan ? LineageIds.Derive(planSuccessor, LineageIds.Next) : planSuccessor;
            execution = LineageIds.Branch(fork, ((char)('a' + control.Target)).ToString());
        }
        var (scope, covered, what) = control.Scope switch
        {
            SimControlScope.Execution or SimControlScope.Branch
                => (AgentControlScope.Execution(execution!.Value), [control.Run], $" of {_paths.GetValueOrDefault(execution.Value, execution.Value.ToString("N"))}"),
            SimControlScope.Attribute => (
                AgentControlScope.Attribute(TeamKey, TeamOf(control.Run)),
                Enumerable.Range(0, _scenario.Runs.Count).Where(run => TeamOf(run) == TeamOf(control.Run)).ToList(),
                $" of {TeamKey}={TeamOf(control.Run)}"),
            _ => (AgentControlScope.Run(runId), (List<int>)[control.Run], ""),
        };
        var controlId = LineageIds.Derive(runId, control.Key);
        _controlLabels[controlId] = string.Create(CultureInfo.InvariantCulture, $"r{control.Run}-{control.Verb}{what}@{control.At.TotalSeconds:0.###}");
        var applied = await _operator.ApplyControlAsync(new AgentControlRequest
        {
            ControlId = controlId,
            Verb = control.Verb,
            Scope = scope,
            RunId = execution is null ? null : runId,
            Actor = "sim",
            Reason = control.Key,
        });
        foreach (var run in covered)
        {
            Record.Controls.Add(new ControlFact(run, control.Verb, controlId, ControlAction.Applied, Now, Trace.Count, control.Scope, execution));
        }
        Trace.Line(Now, $"operator {control.Verb} r{control.Run}{what} epoch {applied.Epoch}");
        if (control.Verb != ControlVerb.Cancel || control.EndAfter is not null)
        {
            _openControls[control] = controlId;
            if (control.EndAfter is { } after)
            {
                Schedule(Now + after, new SimEvent.EndControl(control));
            }
        }
    }

    /// <summary>
    /// Cancels the execution of the run's pending join, which the random execution controls reach only now and then.
    /// </summary>
    private async Task CancelJoinAsync(JoinCancelFault cancel)
    {
        var runId = _entropy.Runs[cancel.Run];
        var observer = new BackWaveClient(_store, _registry, _clock).Agents(_services);
        if ((await observer.GetRunAsync(runId))?.Pending.FirstOrDefault(p => p.Node == nameof(FanAgent.Join)) is not { } join)
        {
            _faults.Veto(cancel, "the run has no pending join");
            return;
        }
        var controlId = LineageIds.Derive(runId, cancel.Key);
        _controlLabels[controlId] = string.Create(CultureInfo.InvariantCulture, $"r{cancel.Run}-CancelJoin@{cancel.At.TotalSeconds:0.###}");
        var applied = await _operator.ApplyControlAsync(new AgentControlRequest
        {
            ControlId = controlId,
            Verb = ControlVerb.Cancel,
            Scope = AgentControlScope.Execution(join.ExecutionId),
            RunId = runId,
            Actor = "sim",
            Reason = cancel.Key,
        });
        Record.Controls.Add(new ControlFact(cancel.Run, ControlVerb.Cancel, controlId, ControlAction.Applied, Now, Trace.Count, SimControlScope.Execution, join.ExecutionId));
        Trace.Line(Now, $"operator Cancel r{cancel.Run} join {_paths.GetValueOrDefault(join.ExecutionId) ?? join.ExecutionId.ToString("N")} epoch {applied.Epoch}");
    }

    private async Task EndAsync(ControlFault control)
    {
        if (!_openControls.Remove(control, out var controlId))
        {
            return;
        }
        var result = control.Verb == ControlVerb.Quarantine
            ? await _operator.ReleaseQuarantineAsync(controlId, "sim")
            : await _operator.LiftControlAsync(controlId, "sim");
        foreach (var applied in Record.Controls.Where(c => c.ControlId == controlId && c.Action == ControlAction.Applied).ToList())
        {
            Record.Controls.Add(applied with { Action = ControlAction.Ended, At = Now, Line = Trace.Count });
        }
        Trace.Line(Now, $"operator ended {control.Verb} r{control.Run} = {result}");
    }

    private async Task SettleAsync()
    {
        _settling = true;
        Trace.Line(Now, "settle");
        foreach (var node in _nodes)
        {
            Resume(node.Process);
            if (node.Process.Status == ProcessStatus.Dead)
            {
                StartNode(node);
            }
        }
        foreach (var control in _openControls.Keys.ToList())
        {
            await EndAsync(control);
        }
    }

    private async Task HeartbeatAsync(int step)
    {
        if ((Now - Start).Ticks % HeartbeatInterval.Ticks != 0)
        {
            return;
        }
        foreach (var node in Rotation(step).Where(node => node.Process.Status == ProcessStatus.Alive && node.Pump.HasWorkInFlight))
        {
            await DriveAsync(node, () => node.Pump.HeartbeatAsync(Now));
        }
    }

    private async Task PumpAsync(int step)
    {
        for (var round = 0; round < RoundCap && _violation is null; round++)
        {
            var progress = Record.Progress;
            foreach (var node in Rotation(step))
            {
                if (node.Process.Status == ProcessStatus.Alive)
                {
                    await DriveAsync(node, () => node.Pump.PumpAsync(Now));
                }
            }
            if (Record.Progress == progress)
            {
                return;
            }
        }
    }

    private IEnumerable<SimNode> Rotation(int step) => _nodes.Skip(step % _nodes.Length).Concat(_nodes.Take(step % _nodes.Length));

    private async Task DriveAsync(SimNode node, Func<Task> drive)
    {
        try
        {
            await drive();
        }
        catch (ProcessHaltedException)
        {
        }
        catch (Exception exception)
        {
            Violate(new Finding(InvariantId.UnexpectedException, $"n{node.Index}", $"{node.Process.Name} pump threw {exception}"));
        }
    }

    private void GuardParked()
    {
        if (_violation is null && _handlers.FirstOrDefault(h => !h.Done && h.ParkedOn is null) is { } loose)
        {
            Violate(new Finding(InvariantId.HandlerNotParked, loose.Label, $"{loose} is neither done nor parked on a call or gate of the harness"));
        }
        _handlers.RemoveAll(h => h.Done);
    }

    private void StartNode(SimNode node)
    {
        node.Generation++;
        node.Process = new SimProcess($"n{node.Index}g{node.Generation}", node.Index);
        var registry = new JobRegistry(_registry.Registrations.Select(registration => Wrap(registration, node.Process)));
        var driver = new NodeDriver(new NodeOptions
        {
            WorkerId = node.Process.Name,
            Policy = new DispatchPolicy.Strict([.. registry.Registrations.Select(r => r.Queue).Append("default").Distinct().Order()]),
            PoolSize = _scenario.PoolSize,
            LeaseDuration = LeaseDuration,
            RetryPolicy = new RetryPolicy { MaxAttempts = 8 },
            RetryOverrides = registry.RetryOverrides,
        });
        node.Pump = new DeterministicPump(driver, new FaultingAgentStore(_store, node.Process, this), registry, _services, _clock);
        Trace.Line(Now, $"{node.Process.Name} started");
    }

    // Each attempt runs in its own DI scope, as a hosted worker runs it, under the handler record that
    // attributes its store calls, scripted calls, and node runs.
    private JobRegistration Wrap(JobRegistration registration, SimProcess process) => new()
    {
        WireName = registration.WireName,
        JobType = registration.JobType,
        Queue = registration.Queue,
        DefaultTags = registration.DefaultTags,
        Deserialize = registration.Deserialize,
        Serialize = registration.Serialize,
        OutputTypeInfo = registration.OutputTypeInfo,
        Retry = registration.Retry,
        Execute = async (services, payload, context, cancellationToken) =>
        {
            var (path, kind) = payload switch
            {
                AgentSlot slot => (PathOf(context.JobId, slot), SlotKinds.Of(slot, await ParentOutputAsync(slot, context.WorkflowId))),
                AgentControlSweep sweep => (SweepPath(context.JobId, sweep), SlotKinds.Of(sweep)),
                _ => ((string?)null, SlotKind.NoOp),
            };
            var handler = new HandlerRecord(process, context.JobId, context.Attempt, path ?? $"{registration.WireName}:{context.JobId:N}", path, cancellationToken)
            {
                Kind = kind,
            };
            _handlers.Add(handler);
            HandlerRecord.Current = handler;
            Trace.Line(Now, $"{handler} starts");
            try
            {
                await using var scope = services.CreateAsyncScope();
                await GateAsync(process, handler);
                await ConsultAsync(handler, FaultPoint.SlotStart);
                handler.PastParentRead = payload is AgentSlot { Parent: null };
                await registration.Execute(scope.ServiceProvider, payload, context, cancellationToken);
            }
            finally
            {
                handler.Done = true;
                // The nodes share one Agents catalog and its marks. A killed process loses its marks, so the
                // callback of a process that died before its outcome write returned marks nothing.
                if (context.OnOutcomeApplied is { } applied)
                {
                    context.OnOutcomeApplied = () =>
                    {
                        if (process.Status != ProcessStatus.Dead)
                        {
                            applied();
                        }
                    };
                }
            }
        },
    };

    // A slot's lineage path: its parent's path and the label its id derives from. Its parent ran before it,
    // so the parent's path is known.
    private string PathOf(Guid jobId, AgentSlot slot)
    {
        if (_paths.TryGetValue(jobId, out var known))
        {
            return known;
        }
        var parent = slot.Parent!.Value;
        var label = slot.Branch is { } branch ? "branch:" + branch
            : LineageIds.Derive(parent, LineageIds.Join) == jobId ? LineageIds.Join
            : LineageIds.Next;
        return _paths[jobId] = $"{_paths[parent]}/{label}";
    }

    // The parent's committed output, read past every wrapper, so the read is no step of the run. A segment's root
    // reads it in its own segment, since the roll-over that is its parent may not have committed yet.
    private async ValueTask<SlotOutput?> ParentOutputAsync(AgentSlot slot, Guid? workflowId) => slot switch
    {
        { Continues: { } address } => RunInvariants.Decode(await _store.Truth.GetStateBlobAsync(workflowId!.Value, address.Bytes)),
        { Parent: { } parent } => RunInvariants.Decode(await _store.Truth.GetJobOutputAsync(parent)),
        _ => null,
    };

    // A sweep's path names its control and pass, so its faults replay whatever ids the run mints.
    private string SweepPath(Guid jobId, AgentControlSweep sweep)
        => _paths[jobId] = $"sweep:{_controlLabels.GetValueOrDefault(sweep.ControlId) ?? sweep.ControlId.ToString("N")}:{(sweep.Resume ? "resume" : sweep.Pass)}";

    /// <summary>
    /// Consults the Fault Map at a handler-side point, and parks the handler if the crash halts its process.
    /// <paramref name="at"/> names a point an attempt reaches more than once, such as a sweep's page.
    /// </summary>
    public async ValueTask ConsultAsync(HandlerRecord handler, FaultPoint point, string? at = null)
    {
        if (TakeCrash(handler, point, at) is { } crash)
        {
            Crash(handler.Process, crash);
            await GateAsync(handler.Process, handler);
        }
    }

    /// <summary>
    /// Consults the Fault Map after a cancel sweep's mark of a run segment committed, before the sweep cancels the
    /// segment's live slots. A kill or a pause parks the handler; a failure throws, so the pump reports the attempt failed.
    /// </summary>
    public async ValueTask ConsultMarkAsync(HandlerRecord handler)
    {
        if (handler.Path is not { } path || handler.Cancelled)
        {
            return;
        }
        if (_faults.MarkCrash(path, $"/mark{handler.Marks++}", handler.Attempt, _settling) is not { } crash || !Allowed(crash, handler.Kind))
        {
            return;
        }
        if (crash.Crash == CrashKind.Fail)
        {
            Trace.Line(Now, $"{handler} Fail at {crash.Key}");
            throw new SimulatedStoreFailureException(crash.Key);
        }
        Crash(handler.Process, crash);
        await GateAsync(handler.Process, handler);
    }

    /// <summary>The crash at a pump-side point of an outcome write for an attempt, or null. The caller applies it.</summary>
    public CrashFault? PumpCrash(Guid jobId, int attempt, FaultPoint point)
        => _paths.GetValueOrDefault(jobId) is { } path && _kinds.GetValueOrDefault((jobId, attempt)) is var kind
           && _faults.Crash(path, null, attempt, point, kind, _settling) is { } crash && Allowed(crash, kind)
            ? crash
            : null;

    private CrashFault? TakeCrash(HandlerRecord handler, FaultPoint point, string? at)
    {
        if (handler.Path is not { } path || handler.Cancelled)
        {
            return null;
        }
        _kinds[(handler.JobId, handler.Attempt)] = handler.Kind;
        return _faults.Crash(path, at, handler.Attempt, point, handler.Kind, _settling) is { } crash && Allowed(crash, handler.Kind) ? crash : null;
    }

    // A pause where the harness cannot pause a process is vetoed. A kill that leaves no node alive is not: the
    // settle phase brings every node back.
    private bool Allowed(CrashFault crash, SlotKind kind)
    {
        if (!FaultLegality.IsLegal(crash.Point, crash.Crash))
        {
            _faults.Veto(crash, $"a {crash.Crash} is illegal at {crash.Point}");
            return false;
        }
        _crashes.Add(new RealizedCrash(kind, crash.Point, crash.Crash));
        return true;
    }

    public void Crash(SimProcess process, CrashFault crash)
    {
        Trace.Line(Now, $"{process.Name} {crash.Crash} at {crash.Key}");
        if (crash.Crash == CrashKind.Kill)
        {
            process.Status = ProcessStatus.Dead;
            process.Deferred.Clear();
            if (crash.ResumeAfter is { } after)
            {
                Schedule(Now + after, new SimEvent.Restart(process.Node!.Value, null));
            }
        }
        else
        {
            process.Status = ProcessStatus.Zombie;
            Schedule(Now + crash.ResumeAfter!.Value, new SimEvent.Resume(process));
        }
    }

    private void Resume(SimProcess process)
    {
        if (process.Status != ProcessStatus.Zombie)
        {
            return;
        }
        process.Status = ProcessStatus.Alive;
        Trace.Line(Now, $"{process.Name} resumes");
        var deferred = process.Deferred.ToList();
        process.Deferred.Clear();
        for (var index = 0; index < deferred.Count; index++)
        {
            if (process.Status != ProcessStatus.Alive)
            {
                if (process.Status == ProcessStatus.Zombie)
                {
                    process.Deferred.InsertRange(0, deferred.Skip(index));
                }
                return;
            }
            deferred[index]();
        }
    }

    public ProcessHaltedException Halted(SimProcess process)
    {
        Trace.Line(Now, $"{process.Name} is halted");
        return new ProcessHaltedException(process.Name);
    }

    /// <summary>
    /// Holds a call of a halted process. The pump's call, or a cancelled handler's, throws, so the pump never
    /// waits on a parked handler. A handler parks until its process resumes, or forever if it died.
    /// </summary>
    public async ValueTask GateAsync(SimProcess process, HandlerRecord? handler)
    {
        while (process.Status != ProcessStatus.Alive)
        {
            if (handler is null || handler.Cancelled)
            {
                throw Halted(process);
            }
            handler.PausedAfterParentRead |= handler.PastParentRead;
            var gate = new Waiter(handler, $"halted on {process.Name}");
            if (process.Status == ProcessStatus.Zombie)
            {
                process.Deferred.Add(() => gate.Completion.TrySetResult(0));
            }
            await ParkAsync(gate);
        }
    }

    /// <summary>A scripted call: the value the Fault Map gives it, after its latency, unless the handler is cancelled first.</summary>
    public async Task<int> CallAsync(AgentContext context, string kind)
    {
        var handler = HandlerRecord.Current ?? throw new InvalidOperationException("A scripted call runs only inside a slot handler.");
        var call = _faults.Call(handler.Path!, handler.Attempt, handler.Calls++, _settling);
        Trace.Line(Now, $"{handler} {kind} call #{call.Index} answers {call.Value} after {call.Latency.TotalMilliseconds} ms");
        var waiter = new Waiter(handler, $"{kind} call #{call.Index}");
        var token = context.CancellationToken;
        waiter.Cancellation = token.Register(() => waiter.Completion.TrySetCanceled(token));
        Schedule(Now + call.Latency, new SimEvent.CallDone(waiter, call.Value));
        if (TakeCrash(handler, FaultPoint.InCall, null) is { } crash)
        {
            Crash(handler.Process, crash);
        }
        var value = await ParkAsync(waiter);
        await ConsultAsync(handler, FaultPoint.AfterCall);
        return value;
    }

    public void Ran(AgentContext context, string inputState, string? signal, string? branches)
    {
        var handler = HandlerRecord.Current ?? throw new InvalidOperationException("A node runs only inside a slot handler.");
        Record.Ledger.Add(new LedgerRow(
            context.RunId, context.ExecutionId, handler.Path!, context.Attempt, context.Node, inputState, signal, branches,
            handler.PausedAfterParentRead, handler.Process.Name, Now, Trace.Count));
        Trace.Line(Now, $"{handler} runs {context.Node} on {inputState[..12]}{(signal is null ? "" : $" with {signal}")}");
    }

    private static async Task<int> ParkAsync(Waiter waiter)
    {
        waiter.Handler.ParkedOn = waiter;
        try
        {
            return await waiter.Completion.Task;
        }
        finally
        {
            waiter.Handler.ParkedOn = null;
            waiter.Cancellation.Dispose();
        }
    }

    private void Schedule(DateTimeOffset at, SimEvent next) => _events.Enqueue(next, (at, _sequence++));

    private void Violate(Finding finding)
    {
        _violation ??= new Violation(finding.Invariant, finding.Subject, finding.Detail, Now);
        Trace.Line(Now, $"violation {_violation}");
    }

    private sealed class SimNode(int index)
    {
        public int Index { get; } = index;

        public int Generation { get; set; }

        public SimProcess Process { get; set; } = null!;

        public DeterministicPump Pump { get; set; } = null!;
    }

    private abstract record SimEvent
    {
        public sealed record CallDone(Waiter Waiter, int Value) : SimEvent;

        public sealed record Resume(SimProcess Process) : SimEvent;

        public sealed record Restart(int Node, RestartFault? Entry) : SimEvent;

        public sealed record Inject(FaultEntry Entry) : SimEvent;

        public sealed record EndControl(ControlFault Control) : SimEvent;

        public sealed record StartRuns : SimEvent;

        public sealed record Settle : SimEvent;
    }

    // The client's, the operator's, and every pump's clock is the loop's virtual time; elapsed time reads it too.
    private sealed class SimClock(AgentSimulation simulation) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => simulation.Now;

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override long GetTimestamp() => simulation.Now.UtcTicks;
    }
}
