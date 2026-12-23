using BackWave.Pro.Agents;
using BackWave.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace BackWave.Tests.Agents;

/// <summary>How a refresher pass splits its rows into claims, and the times it claims and writes them at.</summary>
public sealed class AgentRunSummaryRefresherTests
{
    private static void AllowAll(AgentControlGates gates)
    {
        AgentTestHost.AllowEverything(gates);
        gates.AuthorizeViewRuns = (_, _) => ValueTask.FromResult(true);
    }

    private static async Task<AgentTestHost> CompletedRunsAsync(int runs)
    {
        var host = new AgentTestHost(gates: AllowAll);
        for (var i = 0; i < runs; i++)
        {
            await host.Agents.StartAsync<RouteAgent, RouteState>(new RouteState("start"));
        }
        await host.DrainAsync();
        return host;
    }

    private static Task<AgentRunCount> CompletedAsync(AgentTestHost host)
        => host.Monitor.CountRunsAsync(new AgentRunFilter { Status = AgentRunStatus.Completed }).AsTask();

    [Fact]
    public async Task APass_ClaimsAtMost25RowsAtATime_AndRefreshesAtMost500Runs()
    {
        var host = await CompletedRunsAsync(520);
        var claims = new List<(int Limit, int Claimed)>();
        var store = new AgentHoldTests.HookedHoldStore(host.Harness.Store)
        {
            AfterClaim = (query, claimed) =>
            {
                claims.Add((query.Limit, claimed.Count));
                return ValueTask.CompletedTask;
            },
        };

        await host.RefresherOver(store).PassAsync(CancellationToken.None);

        Assert.Equal(Enumerable.Repeat((25, 25), 20), claims);
        Assert.Equal(new AgentRunCount(500, AtLeast: false), await CompletedAsync(host));
        await host.RefreshAsync();
        Assert.Equal(new AgentRunCount(520, AtLeast: false), await CompletedAsync(host));
    }

    [Fact]
    public async Task AClaimLateInALongPass_HoldsItsRowsAgainstAnotherHost_AndEachWriteHasItsClaimsTime()
    {
        var host = await CompletedRunsAsync(60);
        var clock = new ManualClock { Now = host.Harness.Now };
        var catalog = host.Services.GetRequiredService<AgentCatalog>();
        var takenByTheOtherHost = new List<Guid>();
        var otherHost = new AgentRunSummaryRefresher(
            new AgentHoldTests.HookedHoldStore(host.Harness.Store)
            {
                AfterClaim = (_, claimed) =>
                {
                    takenByTheOtherHost.AddRange(claimed.Select(row => row.RunId));
                    return ValueTask.CompletedTask;
                },
            },
            catalog, clock, NullLogger.Instance);
        var pages = new List<Guid[]>();
        var slowHost = new AgentRunSummaryRefresher(
            new AgentHoldTests.HookedHoldStore(host.Harness.Store)
            {
                AfterClaim = async (_, claimed) =>
                {
                    pages.Add([.. claimed.Select(row => row.RunId)]);
                    clock.Advance(TimeSpan.FromSeconds(2));
                    if (pages.Count == 2)
                    {
                        await otherHost.PassAsync(CancellationToken.None);
                    }
                },
            },
            catalog, clock, NullLogger.Instance);
        var start = clock.Now;

        await slowHost.PassAsync(CancellationToken.None);

        Assert.Equal([25, 25], pages.Take(2).Select(page => page.Length));
        Assert.Empty(pages[1].Intersect(takenByTheOtherHost));
        Assert.Equal(10, takenByTheOtherHost.Count);
        var refreshedAt = (await host.Monitor.ListRunsAsync(new AgentRunListQuery { Limit = 100 })).Runs.ToDictionary(run => run.RunId, run => run.RefreshedAt);
        Assert.All(pages[0], runId => Assert.Equal(start, refreshedAt[runId]));
        Assert.All(pages[1], runId => Assert.Equal(start + TimeSpan.FromSeconds(2), refreshedAt[runId]));
        Assert.Equal(new AgentRunCount(60, AtLeast: false), await CompletedAsync(host));
    }
}
