using System.Diagnostics;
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
              Generates the seed, shrinks its Fault Map to the smallest part that trips the same invariant,
              and prints or writes the plan as JSON.
          replay <plan.json> [--sabotage <name>] [--trace]
              Replays a plan and prints its result, or its whole trace.
        """;

    public static async Task<int> Main(string[] args)
    {
        try
        {
            return args switch
            {
                ["sweep", var first, var last, .. var options] => await SweepAsync(ulong.Parse(first), ulong.Parse(last), new Options(options)),
                ["minimize", var seed, .. var options] => await MinimizeAsync(ulong.Parse(seed), new Options(options)),
                ["replay", var file, .. var options] => await ReplayAsync(file, new Options(options)),
                _ => Fail(),
            };
        }
        catch (FormatException exception)
        {
            return Fail(exception.Message);
        }
    }

    private static async Task<int> SweepAsync(ulong first, ulong last, Options options)
    {
        var watch = Stopwatch.StartNew();
        var red = new SortedDictionary<string, List<ulong>>(StringComparer.Ordinal);
        for (var seed = first; seed <= last; seed++)
        {
            var result = await AgentSimulation.GenerateAsync(AgentScenario.Generate(seed), options.Sabotage);
            if (result.Violation is { } violation)
            {
                Console.WriteLine($"seed {seed}: {violation} ({result.Realized.FaultMap.Count} faults)");
                red.TryAdd(violation.Invariant.ToString(), []);
                red[violation.Invariant.ToString()].Add(seed);
            }
        }
        Console.WriteLine($"{last - first + 1} seeds, {red.Values.Sum(seeds => seeds.Count)} red, {watch.Elapsed.TotalSeconds:0.0} s");
        foreach (var (invariant, seeds) in red)
        {
            Console.WriteLine($"  {invariant}: {string.Join(' ', seeds)}");
        }
        return red.Count == 0 ? 0 : 1;
    }

    private static async Task<int> MinimizeAsync(ulong seed, Options options)
    {
        var generated = await AgentSimulation.GenerateAsync(AgentScenario.Generate(seed), options.Sabotage);
        if (generated.Violation is not { } violation)
        {
            return Fail($"seed {seed} is green under {options.Sabotage}");
        }
        var minimal = await AgentSimulation.MinimizeAsync(generated.Realized, options.Sabotage, violation.Invariant, options.Budget);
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
                        Budget = int.Parse(Value(), System.Globalization.CultureInfo.InvariantCulture);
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
