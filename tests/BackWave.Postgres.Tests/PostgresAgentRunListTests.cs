using BackWave.Pro.Agents;
using BackWave.Storage;

namespace BackWave.Postgres.Tests;

/// <summary>
/// The run list's summary rows on Postgres, whose text columns refuse a string that is not valid UTF-16. A run whose
/// principal or subject holds an unpaired surrogate starts, and its row holds U+FFFD in the surrogate's place.
/// </summary>
[Collection("postgres")]
public sealed class PostgresAgentRunListTests
{
    [Fact]
    public async Task ARunWhosePrincipalAndSubjectHoldUnpairedSurrogates_Starts_AndItsRowHoldsTheReplacementCharacter()
    {
        var host = await PostgresAgentHost.StartAsync();

        var runId = await host.Agents.StartAsync<PostgresSleeperAgent, NapState>(
            new NapState("start"), new AgentStartOptions { Principal = "al\uD83Dice\U0001F600", Subject = "\uDE00ticket\uD83D" });

        var row = Assert.Single(await ((IAgentRunSummaryStore)host.Store).ListRunSummariesAsync(new RunSummaryQuery()));
        Assert.Equal((runId, "al�ice\U0001F600", "�ticket�"), (row.Summary.RunId, row.Summary.Principal, row.Summary.Subject));
    }
}
