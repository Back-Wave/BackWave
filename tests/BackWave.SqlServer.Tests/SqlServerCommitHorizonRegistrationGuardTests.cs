using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using System.Text.RegularExpressions;

namespace BackWave.SqlServer.Tests;

public sealed class SqlServerCommitHorizonRegistrationGuardTests
{
    public static TheoryData<string> Logs => [.. SqlServerJobStore.CommitHorizonLogs.Select(log => log.Log)];

    [Theory]
    [MemberData(nameof(Logs))]
    public void EveryInsertIntoALogUnderACommitHorizon_StartsWithItsRegistration(string log)
    {
        var horizon = Assert.Single(SqlServerJobStore.CommitHorizonLogs, h => h.Log == log);
        var registration = horizon.Register.Trim();
        var insert = new Regex($@"\b(INSERT|MERGE)\s+(INTO\s+)?{Regex.Escape(log)}\b", RegexOptions.IgnoreCase);
        var inserts = 0;
        foreach (var literal in StringLiterals(typeof(SqlServerJobStore).Assembly))
        {
            foreach (Match match in insert.Matches(literal))
            {
                inserts++;
                Assert.True(
                    literal[..match.Index].TrimEnd().EndsWith(registration, StringComparison.Ordinal),
                    $"This insert into {log} does not start with the registration on its commit horizon:{Environment.NewLine}{literal}");
            }
        }

        Assert.True(inserts >= 1, $"The scan found no insert text for {log}, so it read the wrong assembly.");
    }

    // The #US heap holds every string literal the compiled code loads, with constants already folded in.
    private static List<string> StringLiterals(Assembly assembly)
    {
        using var pe = new PEReader(File.OpenRead(assembly.Location));
        var metadata = pe.GetMetadataReader();
        var literals = new List<string>();
        for (var handle = MetadataTokens.UserStringHandle(1); !handle.IsNil; handle = metadata.GetNextHandle(handle))
        {
            literals.Add(metadata.GetUserString(handle));
        }
        return literals;
    }
}
