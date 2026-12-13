using BackWave.Pro.Agents;
using BackWave.Storage;

namespace BackWave.Tests.Agents;

public sealed class AgentRunIndexTests
{
    private static readonly ResearchState Objective = new("find the cause", 0, []);

    private static readonly ScopeAttributes Acme = ScopeAttributes.Empty.With("tenant", "acme").With("region", "eu-west-1");

    [Fact]
    public async Task ARunStart_IndexesTheRunByItsAttributesAndReservedKeys_AndEverySlotMirrorsThemAsTags()
    {
        var host = new AgentTestHost();
        var index = (IRunIndexStore)host.Harness.Store;

        var runId = await host.Agents.StartAsync<ResearchAgent, ResearchState>(Objective, new AgentStartOptions { Attributes = Acme });
        var other = await host.Agents.StartAsync<ResearchAgent, ResearchState>(Objective);
        await host.DrainAsync();

        Assert.Equal([runId], await index.FindRunsAsync("tenant", "acme", null, 10));
        Assert.Equal([runId], await index.FindRunsAsync("region", "eu-west-1", null, 10));
        Assert.Equal([runId], await index.FindRunsAsync("$run", runId.ToString("D"), null, 10));
        Assert.Equal([other], await index.FindRunsAsync("$run", other.ToString("D"), null, 10));
        Assert.Equal(new[] { runId, other }.Order(), await index.FindRunsAsync("$definition", "research", null, 10));
        Assert.Equal(new[] { runId, other }.Order(), await index.FindRunsAsync("$deployment", "default", null, 10));

        var run = (await host.Agents.GetRunAsync(runId))!;
        Assert.Equal(Acme, run.Attributes);
        var slots = await host.SlotsAsync(runId);
        Assert.Equal(7, slots.Count);
        Assert.All(slots, s => Assert.Equal(JobTags.Empty.WithTag("tenant", "acme").WithTag("region", "eu-west-1"), s.Tags));
        Assert.Empty((await host.Agents.GetRunAsync(other))!.Attributes);
    }

    [Fact]
    public async Task ARunStartTheStoreRejects_LeavesNoIndexRow_AndNoRun()
    {
        var entropy = new FixedEntropy();
        var host = new AgentTestHost(entropy);
        var index = (IRunIndexStore)host.Harness.Store;
        await host.Agents.StartAsync<ResearchAgent, ResearchState>(Objective, new AgentStartOptions { Attributes = Acme });

        await Assert.ThrowsAsync<InvalidOperationException>(() => host.Agents.StartAsync<RouteAgent, RouteState>(
            new RouteState("x"), new AgentStartOptions { Attributes = ScopeAttributes.Empty.With("tenant", "second") }).AsTask());

        Assert.Empty(await index.FindRunsAsync("tenant", "second", null, 10));
        Assert.Empty(await index.FindRunsAsync("$definition", "route", null, 10));
        Assert.Equal([entropy.RunId], await index.FindRunsAsync("$run", entropy.RunId.ToString("D"), null, 10));
        Assert.Equal("research", (await host.Agents.GetRunAsync(entropy.RunId))!.Agent);
    }

    [Fact]
    public async Task ARunStartWithAStateOverTheCap_LeavesNoIndexRow_AndNoWorkflow()
    {
        var entropy = new FixedEntropy();
        var host = new AgentTestHost(entropy, bounds: new StoreBounds { MaxStateBlobBytes = 1_000 });
        var index = (IRunIndexStore)host.Harness.Store;

        await Assert.ThrowsAsync<StateBlobTooLargeException>(() => host.Agents.StartAsync<BigAgent, BigState>(
            new BigState(new string('x', 2_000)), new AgentStartOptions { Attributes = Acme }).AsTask());

        Assert.Null(await host.Harness.Store.GetWorkflowAsync(entropy.RunId));
        Assert.Null(await host.Harness.Store.GetJobAsync(entropy.RootSlotId));
        Assert.Empty(await index.FindRunsAsync("tenant", "acme", null, 10));
        Assert.Empty(await index.FindRunsAsync("$run", entropy.RunId.ToString("D"), null, 10));
        Assert.Null(await host.Agents.GetRunAsync(entropy.RunId));
    }

    [Fact]
    public async Task PurgingTheSegment_DeletesItsIndexRows()
    {
        var host = new AgentTestHost();
        var index = (IRunIndexStore)host.Harness.Store;
        var runId = await host.Agents.StartAsync<ResearchAgent, ResearchState>(Objective, new AgentStartOptions { Attributes = Acme });
        await host.DrainAsync();
        Assert.Equal([runId], await index.FindRunsAsync("tenant", "acme", null, 10));

        var purged = await host.Harness.Store.PurgeTerminalAsync(TerminalStateClass.SucceededOrCancelled, host.Harness.Now.AddDays(1), 500);

        Assert.Equal(7, purged);
        Assert.Empty(await index.FindRunsAsync("tenant", "acme", null, 10));
        Assert.Empty(await index.FindRunsAsync("$run", runId.ToString("D"), null, 10));
        Assert.Null(await host.Agents.GetRunAsync(runId));
    }
}
