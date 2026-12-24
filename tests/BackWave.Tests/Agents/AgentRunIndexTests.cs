using System.Data.Common;
using System.Text.Json;
using BackWave.Pro.Agents;
using BackWave.Storage;
using BackWave.Storage.InMemory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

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
        Assert.Equal([runId, other], (await index.FindRunsAsync("$definition", "research", null, 10)).ToHashSet());
        Assert.Equal([runId, other], (await index.FindRunsAsync("$deployment", "default", null, 10)).ToHashSet());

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
    public async Task ASeedAttributeThatTodaysRulesReject_StillReadsBack()
    {
        var entropy = new FixedEntropy();
        var host = new AgentTestHost(entropy);
        var stateBytes = JsonSerializer.SerializeToUtf8Bytes(new BigState("x"), AgentTestJson.Default.BigState);
        var seed = new AgentSeed(
            entropy.RunId, "big", 1, "default", "big", null, null, new Dictionary<string, string> { ["Legacy Key"] = "a b" }, 0,
            host.Harness.Now, entropy.RunKey, StateAddress.Of(entropy.RunKey, stateBytes));
        var root = new NewJob(
            entropy.RootSlotId, AgentSlot.WireName, AgentSlot.Payload(null, JsonSerializer.SerializeToUtf8Bytes(seed, AgentJson.Default.AgentSeed)),
            "default", host.Harness.Now);
        await host.Harness.Store.EnqueueWorkflowAsync(new WorkflowDefinition { WorkflowId = entropy.RunId, Members = [root] }, host.Harness.Now);
        await ((IStateBlobStore)host.Harness.Store).PutStateBlobAsync(entropy.RunId, seed.Input.Bytes, stateBytes);

        var run = (await host.Agents.GetRunAsync(entropy.RunId))!;

        Assert.Equal("a b", run.Attributes["Legacy Key"]);
    }

    [Fact]
    public async Task StartAsync_Fails_WhenTheStoreIndexesRunsButKeepsNoStateBlobs()
    {
        var host = new AgentTestHost();
        var store = new IndexOnlyStore((InMemoryJobStore)host.Harness.Store);
        var agents = new AgentClient(
            store, host.Harness.Client.Clock, host.Services.GetRequiredService<AgentCatalog>(), new FixedEntropy(), NullLogger<AgentClient>.Instance);

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => agents.StartAsync<BigAgent, BigState>(new BigState("x")).AsTask());

        Assert.Contains(nameof(IStateBlobStore), error.Message);
        Assert.Null(await host.Harness.Store.GetWorkflowAsync(new FixedEntropy().RunId));
    }

    [Fact]
    public async Task PurgingTheSegment_DeletesItsIndexRows()
    {
        var host = new AgentTestHost();
        var index = (IRunIndexStore)host.Harness.Store;
        var runId = await host.Agents.StartAsync<ResearchAgent, ResearchState>(Objective, new AgentStartOptions { Attributes = Acme });
        await host.DrainAsync();
        Assert.Equal([runId], await index.FindRunsAsync("tenant", "acme", null, 10));
        var slots = await host.SlotsAsync(runId);

        var purged = await host.Harness.Store.PurgeTerminalAsync(TerminalStateClass.SucceededOrCancelled, host.Harness.Now.AddDays(1), 500);

        Assert.Equal(slots.Count, purged);
        Assert.Empty(await index.FindRunsAsync("tenant", "acme", null, 10));
        Assert.Empty(await index.FindRunsAsync("$run", runId.ToString("D"), null, 10));
        Assert.Null(await host.Agents.GetRunAsync(runId));
    }

    private sealed class IndexOnlyStore(InMemoryJobStore memory) : DelegatingJobStore(memory), IRunIndexStore
    {
        public ValueTask<WorkflowEnqueueResult> StartRunAsync(
            WorkflowDefinition workflow, DateTimeOffset now, ReadOnlyMemory<byte> stateAddress, ReadOnlyMemory<byte> state,
            IReadOnlyCollection<RunAttribute> attributes, IReadOnlyCollection<NewBudget>? budgets = null, RunSummaryValues? summary = null, DbTransaction? transaction = null, CancellationToken cancellationToken = default)
            => memory.StartRunAsync(workflow, now, stateAddress, state, attributes, budgets, summary, transaction, cancellationToken);

        public ValueTask<IReadOnlyList<Guid>> FindRunsAsync(
            string key, string value, Guid? after, int limit, CancellationToken cancellationToken = default)
            => memory.FindRunsAsync(key, value, after, limit, cancellationToken);

        public ValueTask<IReadOnlyList<RunAttribute>> GetRunAttributesAsync(Guid workflowId, CancellationToken cancellationToken = default)
            => memory.GetRunAttributesAsync(workflowId, cancellationToken);
    }
}
