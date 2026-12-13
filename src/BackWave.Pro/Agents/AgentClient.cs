using System.Text.Json;
using BackWave.Storage;

namespace BackWave.Pro.Agents;

/// <summary>Starts agent runs and reads their status. Get it with <c>client.Agents(services)</c> or from DI.</summary>
public interface IAgentClient
{
    /// <summary>Starts a run of <typeparamref name="TAgent"/> at its start node with <paramref name="state"/>.</summary>
    /// <typeparam name="TAgent">A registered agent class.</typeparam>
    /// <typeparam name="TState">The agent's state type.</typeparam>
    /// <param name="state">The state the start node receives.</param>
    /// <param name="options">Who starts the run and what it is about, or null.</param>
    /// <param name="cancellationToken">Cancels the start.</param>
    /// <returns>The new run's id.</returns>
    /// <exception cref="InvalidOperationException">The agent is not registered, or the store does not keep state blobs.</exception>
    ValueTask<Guid> StartAsync<TAgent, TState>(TState state, AgentStartOptions? options = null, CancellationToken cancellationToken = default)
        where TAgent : IAgent<TState>;

    /// <summary>Reads a run's status, the nodes it ran, and its latest committed state.</summary>
    /// <param name="runId">The run to read.</param>
    /// <param name="cancellationToken">Cancels the read.</param>
    /// <returns>The run, or null when no agent run has this id.</returns>
    /// <exception cref="AgentStateIntegrityException">The run's latest state does not match its address.</exception>
    /// <exception cref="InvalidOperationException">
    /// The run's agent is not registered in this host, or the store does not keep state blobs.
    /// </exception>
    ValueTask<AgentRun?> GetRunAsync(Guid runId, CancellationToken cancellationToken = default);

    /// <summary>Reads the run until it is no longer <see cref="AgentRunStatus.Running"/>.</summary>
    /// <param name="runId">The run to wait for.</param>
    /// <param name="pollInterval">How long to wait between reads. Defaults to 1 second.</param>
    /// <param name="cancellationToken">Stops the wait.</param>
    /// <returns>The run in its final status.</returns>
    /// <exception cref="InvalidOperationException">
    /// No agent run has this id, the run's agent is not registered in this host, or the store does not keep state blobs.
    /// </exception>
    ValueTask<AgentRun> WaitAsync(Guid runId, TimeSpan? pollInterval = null, CancellationToken cancellationToken = default);
}

/// <summary>Who starts a run and what it is about.</summary>
public sealed record AgentStartOptions
{
    /// <summary>Who started the run, for example a user id.</summary>
    public string? Principal { get; init; }

    /// <summary>What the run is about, for example a ticket id.</summary>
    public string? Subject { get; init; }
}

/// <summary>Where a run is.</summary>
public enum AgentRunStatus
{
    /// <summary>A node is due or running.</summary>
    Running,

    /// <summary>A node completed the run.</summary>
    Completed,

    /// <summary>A node failed the run, or a node kept failing until its attempts ran out.</summary>
    Failed,

    /// <summary>A node of the run was cancelled.</summary>
    Cancelled,
}

/// <summary>One node execution of a run: the slot that ran it and the node.</summary>
/// <param name="ExecutionId">The node execution, the same across its attempts.</param>
/// <param name="Node">The node it ran.</param>
public sealed record AgentNodeExecution(Guid ExecutionId, string Node);

/// <summary>A run as committed so far.</summary>
public sealed record AgentRun
{
    /// <summary>The run's id.</summary>
    public required Guid RunId { get; init; }

    /// <summary>The agent's name.</summary>
    public required string Agent { get; init; }

    /// <summary>The definition version the run started on.</summary>
    public required int Version { get; init; }

    /// <summary>Where the run is.</summary>
    public required AgentRunStatus Status { get; init; }

    /// <summary>Why the run failed, when <see cref="Status"/> is <see cref="AgentRunStatus.Failed"/>.</summary>
    public string? FailureReason { get; init; }

    /// <summary>Every node execution so far, first to last.</summary>
    public required IReadOnlyList<AgentNodeExecution> History { get; init; }

    /// <summary>The latest committed state, as JSON. Deserialize it with the agent's state type.</summary>
    public required JsonElement State { get; init; }
}

internal sealed class AgentClient(IJobStore store, TimeProvider clock, AgentCatalog catalog, IAgentEntropy entropy) : IAgentClient
{
    /// <summary>The actor the audit record of a run start's reschedule names.</summary>
    internal const string StartActor = "backwave-agents";

    public async ValueTask<Guid> StartAsync<TAgent, TState>(
        TState state, AgentStartOptions? options = null, CancellationToken cancellationToken = default)
        where TAgent : IAgent<TState>
    {
        var agent = catalog.Find<TAgent, TState>();
        var blobs = store as IStateBlobStore ?? throw AgentCatalog.MissingCapability(store);
        var now = clock.GetUtcNow();
        var runId = entropy.NewRunId();
        var runKey = entropy.NewRunKey();
        var stateBytes = agent.Serialize(state);
        var definition = agent.Definition;
        var seed = new AgentSeed(
            runId, definition.Name, definition.Version, catalog.Deployment, definition.Name,
            options?.Principal, options?.Subject, new Dictionary<string, string>(), StartEpoch: 0, now, runKey,
            StateAddress.Of(runKey, stateBytes));
        var rawSeed = JsonSerializer.SerializeToUtf8Bytes(seed, AgentJson.Default.AgentSeed);

        // The root waits until its state is stored, so a failed put leaves no slot that can run.
        var root = new NewJob(
            entropy.NewRootSlotId(), AgentSlot.WireName, AgentSlot.Payload(null, rawSeed), catalog.Queue, DateTimeOffset.MaxValue);
        var created = await store.EnqueueWorkflowAsync(
            new WorkflowDefinition { WorkflowId = runId, Name = definition.Name, Members = [root] },
            now, cancellationToken: cancellationToken).ConfigureAwait(false);
        if (created is not WorkflowEnqueueResult.Ok)
        {
            throw new InvalidOperationException($"Starting agent run {runId} returned {created}.");
        }
        try
        {
            await AgentSlotRunner.PutStateAsync(blobs, seed, runId, stateBytes, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            // Ends the waiting root so the failed run is purged like any finished workflow.
            await store.CancelJobAsync(root.JobId, StartActor, now, CancellationToken.None).ConfigureAwait(false);
            throw;
        }
        var released = await store.RescheduleAsync(root.JobId, now, StartActor, now, cancellationToken: cancellationToken)
            .ConfigureAwait(false);
        return released is RescheduleResult.Rescheduled
            ? runId
            : throw new InvalidOperationException($"Starting agent run {runId}: making its first slot due returned {released}.");
    }

    public async ValueTask<AgentRun?> GetRunAsync(Guid runId, CancellationToken cancellationToken = default)
    {
        if (await store.GetWorkflowAsync(runId, cancellationToken).ConfigureAwait(false) is not { } graph)
        {
            return null;
        }
        var members = graph.Members.ToDictionary(m => m.JobId);
        var gated = graph.Edges.Select(e => e.Child).ToHashSet();
        if (graph.Members.FirstOrDefault(m => m.WireName == AgentSlot.WireName && !gated.Contains(m.JobId)) is not { } root)
        {
            return null;
        }
        var seed = JsonSerializer.Deserialize(AgentSlot.RawSeed(root.Payload), AgentJson.Default.AgentSeed)!;
        var startNode = catalog.Find(seed.Definition).Definition.StartNode;

        var chain = new List<(JobRecord, SlotOutput?)>();
        for (var slot = root; slot is not null; members.TryGetValue(LineageIds.Derive(slot.JobId, LineageIds.Next), out slot))
        {
            SlotOutput? output = null;
            if (slot.State == JobState.Succeeded
                && await store.GetJobOutputAsync(slot.JobId, cancellationToken).ConfigureAwait(false) is { Length: > 0 } bytes)
            {
                output = JsonSerializer.Deserialize(bytes.Span, AgentJson.Default.SlotOutput);
            }
            chain.Add((slot, output));
        }

        var projection = AgentRuns.Project(seed, startNode, chain);
        var blobs = store as IStateBlobStore ?? throw AgentCatalog.MissingCapability(store);
        var state = await AgentSlotRunner.ReadStateAsync(blobs, seed, runId, projection.State, cancellationToken).ConfigureAwait(false);
        using var document = JsonDocument.Parse(state);
        return new AgentRun
        {
            RunId = runId,
            Agent = seed.Definition,
            Version = seed.Version,
            Status = projection.Status,
            FailureReason = projection.FailureReason,
            History = projection.History,
            State = document.RootElement.Clone(),
        };
    }

    public async ValueTask<AgentRun> WaitAsync(Guid runId, TimeSpan? pollInterval = null, CancellationToken cancellationToken = default)
    {
        while (true)
        {
            var run = await GetRunAsync(runId, cancellationToken).ConfigureAwait(false)
                ?? throw new InvalidOperationException($"No agent run has id {runId}.");
            if (run.Status != AgentRunStatus.Running)
            {
                return run;
            }
            await Task.Delay(pollInterval ?? TimeSpan.FromSeconds(1), clock, cancellationToken).ConfigureAwait(false);
        }
    }
}
