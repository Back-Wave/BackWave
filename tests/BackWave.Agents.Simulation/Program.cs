namespace BackWave.Agents.Simulation;

/// <summary>The console runner for long sweeps. The xunit facts are the PR battery; this never gates.</summary>
internal static class Program
{
    public static int Main(string[] args)
    {
        Console.Error.WriteLine("usage: dotnet run --project tests/BackWave.Agents.Simulation -- <command>");
        return args.Length == 0 ? 0 : 2;
    }
}
