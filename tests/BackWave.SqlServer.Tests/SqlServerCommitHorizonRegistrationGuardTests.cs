using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using System.Text.RegularExpressions;

namespace BackWave.SqlServer.Tests;

public sealed class SqlServerCommitHorizonRegistrationGuardTests
{
    // Each log with the fewest insert texts the store has for it, so a scan of the wrong assembly fails.
    public static TheoryData<string, int> Logs => new() { { "backwave.job_transitions", 3 }, { "backwave.agent_audit", 1 } };

    [Fact]
    public void TheLogsUnderTest_AreEveryLogUnderACommitHorizon()
        => Assert.Equal(
            SqlServerJobStore.CommitHorizonLogs.Select(h => h.Log).Order(StringComparer.Ordinal),
            Logs.Select(row => (string)row[0]).Order(StringComparer.Ordinal));

    [Theory]
    [MemberData(nameof(Logs))]
    public void EveryInsertIntoALogUnderACommitHorizon_StartsWithItsRegistration(string log, int fewestInserts)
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

        Assert.True(inserts >= fewestInserts, $"The scan found {inserts} insert texts for {log}, so it read the wrong assembly.");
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
