using BackWave.Agents.Simulation.Plan;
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

    private const double CrashChance = 0.02;
    private const double KillShare = 0.4;
    private const double KillRestartChance = 0.75;

    private static readonly TimeSpan MaxCallLatency = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan DefaultCallLatency = TimeSpan.FromSeconds(1);

    private readonly DeterministicRandom? _random;
    private readonly Dictionary<string, FaultEntry> _map;
    private readonly HashSet<string> _consulted = [];

    private FaultSource(DeterministicRandom? random, IReadOnlyList<FaultEntry> map)
    {
        _random = random;
        _map = map.ToDictionary(entry => entry.Key);
        Timeline = [.. map.Where(entry => entry is SignalFault or ControlFault or RestartFault)];
        Realized.AddRange(Timeline);
    }

    /// <summary>The signals, controls, and restarts, in the order the run schedules them.</summary>
    public IReadOnlyList<FaultEntry> Timeline { get; }

    public List<FaultEntry> Realized { get; } = [];

    public List<string> Vetoes { get; } = [];

    public static FaultSource Replay(AgentFaultPlan plan) => new(null, plan.FaultMap);

    public static FaultSource Generate(AgentScenario scenario)
    {
        var random = new DeterministicRandom(scenario.Seed ^ 0xA6E7_5F00_0326_0000UL);
        return new FaultSource(random, DrawTimeline(random, scenario));
    }

    /// <summary>
    /// The crash at <paramref name="point"/> of an attempt, or null. Each point of an attempt is consulted once.
    /// The settle phase takes none.
    /// </summary>
    public CrashFault? Crash(string path, int attempt, FaultPoint point, bool settling)
    {
        var key = CrashFault.KeyOf(path, attempt, point);
        if (!_consulted.Add(key))
        {
            return null;
        }
        if (_random is null)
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
        if (settling || _random.NextDouble() >= CrashChance)
        {
            return null;
        }
        var kill = !FaultLegality.IsLegal(point, CrashKind.Zombie) || _random.NextDouble() < KillShare;
        TimeSpan? resumeAfter = kill
            ? _random.NextDouble() < KillRestartChance ? Seconds(_random, 5, 60) : null
            : Seconds(_random, 1, 100);
        var crash = new CrashFault(path, attempt, point, kill ? CrashKind.Kill : CrashKind.Zombie, resumeAfter);
        Realized.Add(crash);
        return crash;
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
        var call = new CallFault(path, attempt, index, _random.Next(10), TimeSpan.FromMilliseconds(_random.Next((int)MaxCallLatency.TotalMilliseconds)));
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
                timeline.Add(new SignalFault(At(), run, key, key));
            }
            if (random.Next(4) == 0)
            {
                timeline.Add(new SignalFault(At(), run, $"r{run}-k0", $"r{run}-k0"));
            }
        }
        var controls = random.Next(3);
        for (var index = 0; index < controls; index++)
        {
            var verb = random.Next(3) switch
            {
                0 => ControlVerb.Cancel,
                1 => ControlVerb.Disable,
                _ => ControlVerb.Quarantine,
            };
            var run = random.Next(scenario.Runs.Count);
            var at = At();
            TimeSpan? endAfter = verb != ControlVerb.Cancel && random.Next(10) < 7 ? Seconds(random, 5, 90) : null;
            timeline.Add(new ControlFault(at, run, verb, endAfter));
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

    private static TimeSpan Seconds(DeterministicRandom random, int from, int to) => TimeSpan.FromMilliseconds(random.Next((to - from) * 1000) + (from * 1000));
}
