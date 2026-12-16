using System.Diagnostics;
using System.Globalization;
using BackWave.Agents.Simulation.Harness;
using BackWave.Agents.Simulation.Plan;

namespace BackWave.Agents.Simulation;

/// <summary>The console runner for long sweeps and for minimizing. The xunit facts are the PR battery; this never gates.</summary>
internal static class Program
{
    private const string Usage = """
        usage: dotnet run --project tests/BackWave.Agents.Simulation -- <command>
          sweep <first-seed> <last-seed> [--sabotage <name>]
              Generates each seed, prints one line per red seed and a summary. Exits 1 when any seed is red.
          minimize <seed> [--sabotage <name>] [--budget <n>] [--out <file>]
              Generates the seed, shrinks its Fault Map to the smallest part that trips the same invariant
              at the same subject,
              and prints or writes the plan as JSON.
          replay <plan.json> [--sabotage <name>] [--trace]
              Replays a plan and prints its result, or its whole trace.
          coverage <first-seed> <last-seed>
              Generates each seed and prints the crashes they applied by slot kind, point, and kill/zombie/fail.
              A cell a kind must reach that no seed crashed reads 0!. Exits 1 when any does.
        """;

    public static async Task<int> Main(string[] args)
    {
        try
        {
            return args switch
            {
                ["sweep", var first, var last, .. var options] => await SweepAsync(Seed(first), Seed(last), new Options(options)),
                ["minimize", var seed, .. var options] => await MinimizeAsync(Seed(seed), new Options(options)),
                ["replay", var file, .. var options] => await ReplayAsync(file, new Options(options)),
                ["coverage", var first, var last] => await CoverageAsync(Seed(first), Seed(last)),
                _ => Fail(),
            };
        }
        catch (Exception exception) when (exception is FormatException or OverflowException)
        {
            return Fail(exception.Message);
        }
    }

    private static async Task<int> SweepAsync(ulong first, ulong last, Options options)
    {
        if (last < first)
        {
            return Fail($"the last seed {last} is before the first seed {first}");
        }
        var watch = Stopwatch.StartNew();
        var red = new SortedDictionary<string, List<ulong>>(StringComparer.Ordinal);
        var seeds = 0UL;
        for (var seed = first; ; seed++)
        {
            seeds++;
            var result = await AgentSimulation.GenerateAsync(AgentScenario.Generate(seed), options.Sabotage);
            if (result.Violation is { } violation)
            {
                Console.WriteLine($"seed {seed}: {violation} ({result.Realized.FaultMap.Count} faults)");
                red.TryAdd(violation.Invariant.ToString(), []);
                red[violation.Invariant.ToString()].Add(seed);
            }
            if (seed == last)
            {
                break;
            }
        }
        Console.WriteLine($"{seeds} seeds, {red.Values.Sum(list => list.Count)} red, {watch.Elapsed.TotalSeconds:0.0} s");
        foreach (var (invariant, redSeeds) in red)
        {
            Console.WriteLine($"  {invariant}: {string.Join(' ', redSeeds)}");
        }
        return red.Count == 0 ? 0 : 1;
    }

    private static async Task<int> CoverageAsync(ulong first, ulong last)
    {
        if (last < first)
        {
            return Fail($"the last seed {last} is before the first seed {first}");
        }
        var crashes = new List<RealizedCrash>();
        for (var seed = first; ; seed++)
        {
            crashes.AddRange((await AgentSimulation.GenerateAsync(AgentScenario.Generate(seed))).Crashes);
            if (seed == last)
            {
                break;
            }
        }
        var tally = CrashCoverage.Tally(crashes);
        Console.Write(CrashCoverage.Table(tally));
        var missing = CrashCoverage.Cells.Count(cell => !tally.ContainsKey(cell));
        Console.WriteLine($"{crashes.Count} crashes, {CrashCoverage.Cells.Count()} cells, {missing} never crashed");
        return missing == 0 ? 0 : 1;
    }

    private static async Task<int> MinimizeAsync(ulong seed, Options options)
    {
        var generated = await AgentSimulation.GenerateAsync(AgentScenario.Generate(seed), options.Sabotage);
        if (generated.Violation is not { } violation)
        {
            return Fail($"seed {seed} is green under {options.Sabotage}");
        }
        var minimal = await AgentSimulation.MinimizeAsync(generated.Realized, options.Sabotage, violation, options.Budget);
        Console.Error.WriteLine($"seed {seed}: {violation.Invariant}, {generated.Realized.FaultMap.Count} faults shrunk to {minimal.FaultMap.Count}");
        if (options.Out is { } path)
        {
            await File.WriteAllTextAsync(path, minimal.ToJson() + "\n");
        }
        else
        {
            Console.WriteLine(minimal.ToJson());
        }
        return 0;
    }

    private static async Task<int> ReplayAsync(string file, Options options)
    {
        var plan = AgentFaultPlan.FromJson(await File.ReadAllTextAsync(file));
        var result = await AgentSimulation.ReplayAsync(plan, options.Sabotage, options.Trace);
        Console.WriteLine(options.Trace ? string.Join('\n', result.Trace!) : result.ToString());
        return result.Violation is null ? 0 : 1;
    }

    private static ulong Seed(string text)
        => ulong.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var seed)
            ? seed
            : throw new FormatException($"a seed is a whole number from 0 to {ulong.MaxValue}, not {text}");

    private static int Fail(string? reason = null)
    {
        if (reason is not null)
        {
            Console.Error.WriteLine(reason);
        }
        Console.Error.WriteLine(Usage);
        return 2;
    }

    private sealed class Options
    {
        public Options(string[] args)
        {
            for (var index = 0; index < args.Length; index++)
            {
                string Value() => ++index < args.Length ? args[index] : throw new FormatException($"{args[index - 1]} needs a value");
                switch (args[index])
                {
                    case "--sabotage":
                        Sabotage = Enum.TryParse<Sabotage>(Value(), out var sabotage) ? sabotage : throw new FormatException($"no sabotage {args[index]}");
                        break;
                    case "--budget":
                        Budget = int.TryParse(Value(), NumberStyles.None, CultureInfo.InvariantCulture, out var budget) && budget > 0
                            ? budget
                            : throw new FormatException($"a budget is a positive whole number, not {args[index]}");
                        break;
                    case "--out":
                        Out = Value();
                        break;
                    case "--trace":
                        Trace = true;
                        break;
                    default:
                        throw new FormatException($"unknown option {args[index]}");
                }
            }
        }

        public Sabotage Sabotage { get; } = Sabotage.None;

        public int Budget { get; } = 200;

        public string? Out { get; }

        public bool Trace { get; }
    }
}
