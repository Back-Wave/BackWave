using System.Text.Json;
using BackWave.Jobs;
using BackWave.Storage;
using Microsoft.Extensions.DependencyInjection;

namespace BackWave.Pro.Agents;

internal sealed partial class AgentSlotRunner
{
    /// <summary>
    /// Starts child run <paramref name="child"/> of <paramref name="route"/>, unless an earlier attempt did, and
    /// enqueues its watch. The start reads the controls fresh and checks them at the child start, where a drain
    /// never refuses. The child inherits the run's principal and subject, takes the attributes the node gave it,
    /// records the run's chain with the run last, and gets its own agent's budgets. Null when the child runs;
    /// otherwise why the controls refused it, and nothing is stored.
    /// </summary>
    private async ValueTask<string?> StartChildAsync(
        IServiceProvider services, IJobStore store, IStateBlobStore blobs, AgentSeed seed, Guid workflowId, ChildRoute route, Guid child,
        TimeProvider clock, CancellationToken cancellationToken)
    {
        if (await store.GetWorkflowAsync(child, cancellationToken).ConfigureAwait(false) is null)
        {
            var agent = catalog.Find(route.Definition);
            var definition = agent.Definition;
            var state = await ReadStateAsync(blobs, seed, workflowId, route.State, cancellationToken).ConfigureAwait(false);
            var controls = await ((IAgentControlStore)store).ReadControlsAsync(cancellationToken).ConfigureAwait(false);
            var entropy = services.GetRequiredService<IAgentEntropy>();
            var now = clock.GetUtcNow();
            var runKey = entropy.NewRunKey();
            var childSeed = new AgentSeed(
                child, definition.Name, definition.Version, catalog.Deployment, definition.Name, seed.Principal, seed.Subject, route.Attributes,
                controls.Epoch, now, runKey, StateAddress.Of(runKey, state.Span), definition.Capabilities, [.. seed.Chain, Delegator.Of(seed)]);
            var decision = AgentControlRules.Decide(ControlPoint.ChildStart, AgentRuns.Subject(childSeed, null, null), controls.Active);
            if (decision.Mode != AgentControlMode.Proceed)
            {
                return $"The controls refused the child's start. {string.Join(" ", decision.Reasons)}";
            }
            var rawSeed = JsonSerializer.SerializeToUtf8Bytes(childSeed, AgentJson.Default.AgentSeed);
            var root = new NewJob(entropy.NewRootSlotId(), AgentSlot.WireName, AgentSlot.Payload(null, rawSeed), catalog.Queue, now)
            {
                Tags = AgentRuns.Tags(childSeed),
            };
            var started = await ((IRunIndexStore)store).StartRunAsync(
                new WorkflowDefinition { WorkflowId = child, Name = definition.Name, Members = [root] },
                now, childSeed.Input.Bytes, state, AgentRuns.IndexRows(childSeed),
                [.. agent.RunBudgets.Select(budget => BudgetRules.Own(child, child, budget))], cancellationToken: cancellationToken).ConfigureAwait(false);
            if (started is not (WorkflowEnqueueResult.Ok or WorkflowEnqueueResult.DuplicateWorkflow))
            {
                throw new InvalidOperationException($"Agent run {seed.RunId}: starting child run {child} returned {started}.");
            }
        }
        var watchedAt = clock.GetUtcNow();
        await store.EnqueueAsync(AgentChildWatch.First(child, catalog.Queue, watchedAt), watchedAt, cancellationToken: cancellationToken).ConfigureAwait(false);
        return null;
    }

    /// <summary>
    /// Ends the run at this slot with <paramref name="ended"/>. A child run also appends the slot that reports its
    /// end to the run above it.
    /// </summary>
    private async ValueTask EndAsync(
        IJobStore store, AgentSeed seed, byte[] rawSeed, JobTags tags, Guid workflowId, JobContext context, SlotOutput.Ended ended, TimeProvider clock,
        CancellationToken cancellationToken)
    {
        context.SetOutput<SlotOutput>(ended, AgentJson.Default.SlotOutput);
        if (AgentRuns.AppendsSuccessor(ended, isChild: seed.Chain.Count > 0))
        {
            var now = clock.GetUtcNow();
            await AppendAsync(store, seed, workflowId, context, [AgentRuns.Successor(context.JobId, rawSeed, catalog.Queue, tags, now)], now, cancellationToken)
                .ConfigureAwait(false);
        }
    }
}
