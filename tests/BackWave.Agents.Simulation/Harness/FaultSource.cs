using BackWave.Agents.Simulation.Plan;
using BackWave.Pro.Agents;
using BackWave.Storage;
using DeterministicRandom = BackWave.Tests.Simulation.DeterministicRandom;

namespace BackWave.Agents.Simulation.Harness;

/// <summary>
/// Answers the consults of one run. Generation draws each answer from a seeded random stream and records it;
/// replay reads only the Fault Map, and a scripted call with no entry gets <see cref="DefaultCall"/>. The
/// realized map, the entries a run used, replays to the same run.
/// </summary>
internal sealed class FaultSource
{
    public const int DefaultCallValue = 1;

    private const double KillRestartChance = 0.75;

    private static readonly TimeSpan MaxCallLatency = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan DefaultCallLatency = TimeSpan.FromSeconds(1);

    private readonly DeterministicRandom? _random;
    private readonly DeterministicRandom? _marks;
    private readonly DeterministicRandom? _graphs;
    private readonly HashSet<string> _graphRuns;
    private readonly Dictionary<string, FaultEntry> _map;
    private readonly HashSet<string> _consulted = [];

    private FaultSource(
        DeterministicRandom? random, DeterministicRandom? marks, DeterministicRandom? graphs, HashSet<string> graphRuns, IReadOnlyList<FaultEntry> map)
    {
        _random = random;
        _marks = marks;
        _graphs = graphs;
        _graphRuns = graphRuns;
        _map = map.ToDictionary(entry => entry.Key);
        Timeline = [.. map.Where(entry => entry is SignalFault or ControlFault or JoinCancelFault or RestartFault or CleanupFault)];
        Realized.AddRange(Timeline);
    }

    /// <summary>The signals, controls, and restarts, in the order the run schedules them.</summary>
    public IReadOnlyList<FaultEntry> Timeline { get; }

    public List<FaultEntry> Realized { get; } = [];

    public List<string> Vetoes { get; } = [];

    public static FaultSource Replay(AgentFaultPlan plan) => new(null, null, null, [], plan.FaultMap);

    public static FaultSource Generate(AgentScenario scenario)
    {
        var random = new DeterministicRandom(scenario.Seed ^ 0xA6E7_5F00_0326_0000UL);
        var marks = new DeterministicRandom(scenario.Seed ^ 0x5E6D_0000_0000_0000UL);
        FaultEntry[] drawn = [.. LiftCancels(scenario, DrawTimeline(random, scenario)), .. DrawJoinCancels(scenario), .. DrawCleanups(scenario)];
        var keys = drawn.Select(entry => entry.Key).ToHashSet();
        // The graph runs' crashes and calls draw from a stream of their own, so adding them left every other run's
        // draws as they were. A new run still shifts each seed's interleaving, so a test that pins a race to a seed
        // sweeps for its seed again.
        var graphs = new DeterministicRandom(scenario.Seed ^ 0x6A40_0000_0000_0000UL);
        HashSet<string> graphRuns = [.. scenario.Runs.Select((start, run) => (start, run)).Where(r => r.start.Agent is SimAgentKind.Graph or SimAgentKind.LoopGraph).Select(r => $"r{r.run}")];
        return new FaultSource(random, marks, graphs, graphRuns, [.. drawn, .. DrawBranchDrains(scenario).Where(entry => keys.Add(entry.Key))]);
    }

    /// <summary>The stream that answers the consults of the slot at <paramref name="path"/>.</summary>
    private DeterministicRandom StreamOf(string path)
    {
        var root = path.IndexOf('/') is var slash and >= 0 ? path[..slash] : path;
        return _graphRuns.Contains(root) ? _graphs! : _random!;
    }

    /// <summary>
    /// The odds that one of an attempt's first two tries crashes, by what the attempt does. The kinds a battery
    /// seed runs few of get higher odds. A later try crashes at <see cref="LateOdds"/>, so a slot rarely runs
    /// out of attempts.
    /// </summary>
    private static readonly Dictionary<SlotKind, double> Odds = new()
    {
        [SlotKind.Node] = 0.25,
        [SlotKind.Wait] = 0.3,
        [SlotKind.Branch] = 0.4,
        [SlotKind.Fork] = 0.5,
        [SlotKind.Join] = 0.7,
        [SlotKind.Release] = 1,
        [SlotKind.Delayed] = 1,
        [SlotKind.ControlHeld] = 0.8,
        [SlotKind.Resumed] = 1,
        [SlotKind.RollOver] = 0.7,
        [SlotKind.SweepFirstPass] = 0.8,
        [SlotKind.SweepSecondPass] = 0.8,
        [SlotKind.SweepResume] = 0.8,
    };

    private const double LateOdds = 0.1;

    /// <summary>The odds that a cancel sweep's attempt crashes after one of its marks, each crash kind alike.</summary>
    private const double MarkOdds = 0.25;

    private static readonly CrashKind[] MarkCrashes = [CrashKind.Kill, CrashKind.Zombie, CrashKind.Fail];

    private readonly Dictionary<(string Path, int Attempt, SlotKind Kind), (FaultPoint Point, CrashKind Crash)?> _targets = [];

    /// <summary>
    /// The crash at <paramref name="point"/> of an attempt, or null. Each point of an attempt is consulted once;
    /// <paramref name="at"/> names a point an attempt reaches more than once. Generation draws, at an attempt's
    /// first consult as each kind, whether it crashes and at which point and how, uniformly over the cells
    /// the kind reaches, so the crashes spread over every cell rather than piling up at the first points. The
    /// settle phase takes none.
    /// </summary>
    public CrashFault? Crash(string path, string? at, int attempt, FaultPoint point, SlotKind kind, bool settling)
    {
        var key = CrashFault.KeyOf(path + at, attempt, point);
        if (!_consulted.Add(key))
        {
            return null;
        }
        if (_random is null)
        {
            return Replayed(key, settling);
        }
        if (settling)
        {
            return null;
        }
        var random = StreamOf(path);
        if (!_targets.TryGetValue((path, attempt, kind), out var target))
        {
            target = random.NextDouble() < (attempt <= 2 ? Odds.GetValueOrDefault(kind) : LateOdds) && CrashCoverage.Reached.TryGetValue(kind, out var points)
                ? Aim(random, points)
                : null;
            _targets[(path, attempt, kind)] = target;
        }
        if (target?.Point != point)
        {
            return null;
        }
        _targets[(path, attempt, kind)] = null;
        TimeSpan? resumeAfter = target.Value.Crash == CrashKind.Kill
            ? random.NextDouble() < KillRestartChance ? Seconds(random, 5, 60) : null
            : Seconds(random, 1, 100);
        var crash = new CrashFault(path + at, attempt, point, target.Value.Crash, resumeAfter);
        Realized.Add(crash);
        return crash;
    }

    /// <summary>
    /// The crash after mark <paramref name="at"/> of a cancel sweep's attempt, or null: the mark committed, and the
    /// attempt has not cancelled the segment's live slots yet. Generation draws it from a stream of its own, so the
    /// crashes a seed draws at every other point stay as they were. The settle phase takes none.
    /// </summary>
    public CrashFault? MarkCrash(string path, string at, int attempt, bool settling)
    {
        var key = CrashFault.KeyOf(path + at, attempt, FaultPoint.AfterSegmentMark);
        if (!_consulted.Add(key))
        {
            return null;
        }
        if (_marks is null)
        {
            return Replayed(key, settling);
        }
        if (settling || _marks.NextDouble() >= MarkOdds)
        {
            return null;
        }
        var kind = MarkCrashes[_marks.Next(MarkCrashes.Length)];
        TimeSpan? resumeAfter = kind switch
        {
            CrashKind.Kill => _marks.NextDouble() < KillRestartChance ? Seconds(_marks, 5, 60) : null,
            CrashKind.Zombie => Seconds(_marks, 1, 100),
            _ => null,
        };
        var crash = new CrashFault(path + at, attempt, FaultPoint.AfterSegmentMark, kind, resumeAfter);
        Realized.Add(crash);
        return crash;
    }

    private CrashFault? Replayed(string key, bool settling)
    {
        if (!_map.TryGetValue(key, out var entry))
        {
            return null;
        }
        if (settling)
        {
            Vetoes.Add($"{key}: the settle phase takes no faults");
            return null;
        }
        Realized.Add(entry);
        return (CrashFault)entry;
    }

    private static (FaultPoint Point, CrashKind Crash) Aim(DeterministicRandom random, FaultPoint[] points)
    {
        var point = points[random.Next(points.Length)];
        return (point, FaultLegality.IsLegal(point, CrashKind.Zombie) && random.Next(2) == 0 ? CrashKind.Zombie : CrashKind.Kill);
    }

    /// <summary>The answer and latency of scripted call <paramref name="index"/> of an attempt. The settle phase gets the default.</summary>
    public CallFault Call(string path, int attempt, int index, bool settling)
    {
        var key = CallFault.KeyOf(path, attempt, index);
        _consulted.Add(key);
        if (settling)
        {
            return new CallFault(path, attempt, index, DefaultCallValue, DefaultCallLatency);
        }
        if (_random is null)
        {
            if (_map.TryGetValue(key, out var entry))
            {
                Realized.Add(entry);
                return (CallFault)entry;
            }
            return new CallFault(path, attempt, index, DefaultCallValue, DefaultCallLatency);
        }
        var random = StreamOf(path);
        var call = new CallFault(path, attempt, index, random.Next(10), TimeSpan.FromMilliseconds(random.Next((int)MaxCallLatency.TotalMilliseconds)));
        Realized.Add(call);
        return call;
    }

    /// <summary>
    /// Records why <paramref name="entry"/> was not applied. A vetoed crash leaves the realized map, since it
    /// changed nothing. A vetoed restart stays: its instant was still a step of the run.
    /// </summary>
    public void Veto(FaultEntry entry, string reason)
    {
        if (entry is CrashFault)
        {
            Realized.Remove(entry);
        }
        Vetoes.Add($"{entry.Key}: {reason}");
    }

    /// <summary>The crashes and calls of the map that the run never reached.</summary>
    public IEnumerable<FaultEntry> Unused
        => _map.Values.Where(entry => entry is CrashFault or CallFault && !_consulted.Contains(entry.Key));

    private static List<FaultEntry> DrawTimeline(DeterministicRandom random, AgentScenario scenario)
    {
        var horizonMs = (int)scenario.Horizon.TotalMilliseconds;
        TimeSpan At() => TimeSpan.FromMilliseconds(random.Next(horizonMs));
        var timeline = new List<FaultEntry>();
        var keys = new HashSet<string>();
        void AddAtAFreeInstant(FaultEntry entry, Func<TimeSpan, FaultEntry> redrawAt)
        {
            while (!keys.Add(entry.Key))
            {
                entry = redrawAt(At());
            }
            timeline.Add(entry);
        }
        for (var run = 0; run < scenario.Runs.Count; run++)
        {
            if (scenario.Runs[run].Agent is not (SimAgentKind.CollectWithDeadline or SimAgentKind.CollectWithoutDeadline))
            {
                continue;
            }
            var count = 1 + random.Next(3);
            for (var index = 0; index < count; index++)
            {
                var key = $"r{run}-k{index}";
                var signal = new SignalFault(At(), run, key, key);
                AddAtAFreeInstant(signal, at => signal with { At = at });
            }
            if (random.Next(4) == 0)
            {
                var resend = new SignalFault(At(), run, $"r{run}-k0", $"r{run}-k0");
                AddAtAFreeInstant(resend, at => resend with { At = at });
            }
        }
        var controls = 1 + random.Next(3);
        for (var index = 0; index < controls; index++)
        {
            var verb = random.Next(4) switch
            {
                0 => ControlVerb.Cancel,
                1 => ControlVerb.Disable,
                2 => ControlVerb.Drain,
                _ => ControlVerb.Quarantine,
            };
            // The graph runs are left out of the controls drawn by run index, so adding them left every other run's draws
            // as they were. Each still takes a control through its team attribute.
            int[] targets = [.. scenario.Runs.Index().Where(r => r.Item.Agent is not (SimAgentKind.Graph or SimAgentKind.LoopGraph)).Select(r => r.Index)];
            var run = targets[random.Next(targets.Length)];
            var at = At();
            TimeSpan? endAfter = verb != ControlVerb.Cancel && random.Next(10) < 7 ? Seconds(random, 5, 90) : null;
            var scope = random.Next(4) switch
            {
                2 => SimControlScope.Execution,
                3 => SimControlScope.Attribute,
                _ => SimControlScope.Run,
            };
            var control = new ControlFault(at, run, verb, endAfter, scope, scope == SimControlScope.Execution ? random.Next(NodeResult<object>.FanOut.MaxBranches) : 0);
            AddAtAFreeInstant(control, next => control with { At = next });
        }
        for (var node = 0; node < scenario.Nodes; node++)
        {
            if (random.Next(5) == 0)
            {
                timeline.Add(new RestartFault(At(), node));
            }
        }
        return timeline;
    }

    /// <summary>
    /// Lifts half of the cancels of <paramref name="timeline"/>, 1 to 60 s after each applies, so a lift can land while
    /// the cancel's sweep runs or before a retry of it. It draws from a stream of its own, so every other fault of a
    /// seed stays as it was.
    /// </summary>
    private static List<FaultEntry> LiftCancels(AgentScenario scenario, List<FaultEntry> timeline)
    {
        var random = new DeterministicRandom(scenario.Seed ^ 0x11F7_0000_0000_0000UL);
        var lifted = new List<FaultEntry>(timeline.Count);
        foreach (var entry in timeline)
        {
            lifted.Add(entry is ControlFault { Verb: ControlVerb.Cancel } cancel && random.Next(2) == 0 ? cancel with { EndAfter = Seconds(random, 1, 60) } : entry);
        }
        return lifted;
    }

    /// <summary>
    /// A cancel of the pending join of a fan-out run in a third of the seeds, early enough to find its branches
    /// live, and in half of those a disable or a quarantine of the first branch, applied before the fork appends it,
    /// so the join waits on a held branch. It draws from a stream of its own, so every other fault of a seed stays as it was.
    /// </summary>
    private static IEnumerable<FaultEntry> DrawJoinCancels(AgentScenario scenario)
    {
        var random = new DeterministicRandom(scenario.Seed ^ 0x0380_0000_0000_0000UL);
        for (var run = 0; run < scenario.Runs.Count; run++)
        {
            if (scenario.Runs[run].Agent == SimAgentKind.FanOut && random.Next(3) == 0)
            {
                yield return new JoinCancelFault(Seconds(random, 0, 40), run);
                if (random.Next(2) == 0)
                {
                    var verb = random.Next(2) == 0 ? ControlVerb.Disable : ControlVerb.Quarantine;
                    TimeSpan? endAfter = random.Next(10) < 7 ? Seconds(random, 5, 90) : null;
                    yield return new ControlFault(TimeSpan.FromMilliseconds(random.Next(1000)), run, verb, endAfter, SimControlScope.Branch);
                }
            }
        }
    }

    /// <summary>
    /// A drain of the first branch of one fan-out run in three, applied before the fork appends it, and in
    /// half of those a disable or a quarantine of the same branch, so the join waits on a held branch and reads the drain.
    /// It draws from a stream of its own, so every other fault of a seed stays as it was.
    /// </summary>
    private static IEnumerable<FaultEntry> DrawBranchDrains(AgentScenario scenario)
    {
        var random = new DeterministicRandom(scenario.Seed ^ 0x0387_0000_0000_0000UL);
        for (var run = 0; run < scenario.Runs.Count; run++)
        {
            if (scenario.Runs[run].Agent == SimAgentKind.FanOut && random.Next(3) == 0)
            {
                TimeSpan? drainEndsAfter = random.Next(10) < 7 ? Seconds(random, 5, 90) : null;
                yield return new ControlFault(TimeSpan.FromMilliseconds(random.Next(1000)), run, ControlVerb.Drain, drainEndsAfter, SimControlScope.Branch);
                if (random.Next(2) == 0)
                {
                    var verb = random.Next(2) == 0 ? ControlVerb.Disable : ControlVerb.Quarantine;
                    TimeSpan? endAfter = random.Next(10) < 7 ? Seconds(random, 5, 90) : null;
                    yield return new ControlFault(TimeSpan.FromMilliseconds(random.Next(1000)), run, verb, endAfter, SimControlScope.Branch);
                }
            }
        }
    }

    private static IEnumerable<FaultEntry> DrawCleanups(AgentScenario scenario)
    {
        var random = new DeterministicRandom(scenario.Seed ^ 0xC1EA_0000_0000_0000UL);
        if (random.Next(2) == 0)
        {
            yield return new CleanupFault(Seconds(random, 0, 10));
        }
    }

    private static TimeSpan Seconds(DeterministicRandom random, int from, int to) => TimeSpan.FromMilliseconds(random.Next((to - from) * 1000) + (from * 1000));
}
