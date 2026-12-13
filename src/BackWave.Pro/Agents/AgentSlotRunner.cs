using System.Text.Json;
using BackWave.Jobs;
using BackWave.Storage;

namespace BackWave.Pro.Agents;

/// <summary>
/// Runs one <c>agent-slot</c> attempt: read the committed route, run the node, put the new state, set the
/// output to its address, and append the successor when the node continued. The fenced outcome write that
/// follows decides which attempt's output counts. A slot whose parent's committed output ended the run
/// succeeds with no output and appends nothing.
/// </summary>
internal sealed class AgentSlotRunner(AgentCatalog catalog)
{
    public async Task RunAsync(IServiceProvider services, AgentSlot slot, JobContext context, CancellationToken cancellationToken)
    {
        var store = context.Store ?? throw new InvalidOperationException("An agent slot runs only on a handler-execution context.");
        var blobs = store as IStateBlobStore ?? throw AgentCatalog.MissingCapability(store);
        var workflowId = context.WorkflowId ?? throw new InvalidOperationException($"Agent slot {context.JobId} is not a workflow member.");
        var clock = context.Clock ?? TimeProvider.System;

        var rawSeed = AgentSlot.RawSeed(context.Payload!.Value);
        var seed = JsonSerializer.Deserialize(rawSeed, AgentJson.Default.AgentSeed)!;
        var agent = catalog.Find(seed.Definition);

        SlotOutput? parentOutput = null;
        if (slot.Parent is { } parent)
        {
            var read = await context.GetDependencyOutputAsync(parent.ToString("D"), AgentJson.Default.SlotOutput, cancellationToken)
                .ConfigureAwait(false);
            parentOutput = read.HasOutput ? read.Output : null;
        }
        if (AgentRuns.Resolve(slot, seed, agent.Definition.StartNode, parentOutput) is not var (node, input))
        {
            return;
        }

        var state = await ReadStateAsync(blobs, seed, workflowId, input, cancellationToken).ConfigureAwait(false);
        var step = await agent.RunNodeAsync(
            services, node, state, new AgentContext(seed.RunId, context.JobId, context.Attempt, node, cancellationToken))
            .ConfigureAwait(false);

        StateAddress? written = step switch
        {
            NodeStep.Continue c => await PutStateAsync(blobs, seed, workflowId, c.State, cancellationToken).ConfigureAwait(false),
            NodeStep.Complete c => await PutStateAsync(blobs, seed, workflowId, c.State, cancellationToken).ConfigureAwait(false),
            _ => null,
        };
        context.SetOutput(AgentRuns.Output(node, input, step, written), AgentJson.Default.SlotOutput);

        if (step is NodeStep.Continue)
        {
            var successor = AgentRuns.Successor(context.JobId, rawSeed, catalog.Queue, AgentRuns.Tags(seed), clock.GetUtcNow());
            var appended = await store.EnqueueWorkflowAsync(
                new WorkflowDefinition { WorkflowId = workflowId, Members = [successor], IsAppend = true },
                clock.GetUtcNow(), cancellationToken: cancellationToken).ConfigureAwait(false);
            if (appended is not (WorkflowEnqueueResult.Ok or WorkflowEnqueueResult.DuplicateMember))
            {
                throw new InvalidOperationException($"Agent run {seed.RunId}: appending the next slot returned {appended}.");
            }
        }
    }

    internal static async ValueTask<ReadOnlyMemory<byte>> ReadStateAsync(
        IStateBlobStore blobs, AgentSeed seed, Guid workflowId, StateAddress address, CancellationToken cancellationToken)
    {
        var bytes = await blobs.GetStateBlobAsync(workflowId, address.Bytes, cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidOperationException($"Agent run {seed.RunId}: no state is stored at address {address}.");
        return address.Matches(seed.RunKey, bytes.Span)
            ? bytes
            : throw new AgentStateIntegrityException(seed.RunId, address.ToString());
    }

    internal static async ValueTask<StateAddress> PutStateAsync(
        IStateBlobStore blobs, AgentSeed seed, Guid workflowId, byte[] state, CancellationToken cancellationToken)
    {
        var address = StateAddress.Of(seed.RunKey, state);
        var put = await blobs.PutStateBlobAsync(workflowId, address.Bytes, state, cancellationToken: cancellationToken)
            .ConfigureAwait(false);
        return put is StateBlobPutResult.WorkflowNotFound
            ? throw new InvalidOperationException($"Agent run {seed.RunId}: its workflow {workflowId} no longer exists.")
            : address;
    }
}
