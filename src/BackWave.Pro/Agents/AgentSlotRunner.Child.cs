using System.Text.Json;
using BackWave.Jobs;
using BackWave.Storage;
using Microsoft.Extensions.DependencyInjection;

namespace BackWave.Pro.Agents;

internal sealed partial class AgentSlotRunner
{
    /// <summary>
    /// Starts the child run of <paramref name="route"/> that the start slot of <paramref name="lineage"/> names,
    /// unless the run index finds a segment of it that an earlier attempt of this slot, or of the held slot whose work
    /// it resumes, started, and enqueues its watch. The start reads the controls fresh and checks them at the child
    /// start, where a drain never refuses: a cancel refuses the child, and a disable or quarantine holds this run until
    /// it is lifted. The child inherits the run's principal and subject, takes the attributes the node gave it,
    /// extends the run's chain, and gets its own agent's budgets. Nothing is stored unless the child starts.
    /// </summary>
    private async ValueTask<ChildStart> StartChildAsync(
        IServiceProvider services, IJobStore store, IStateBlobStore blobs, AgentSeed seed, Guid workflowId, ChildRoute route,
        SlotLineage lineage, TimeProvider clock, CancellationToken cancellationToken)
    {
        var child = ChildReports.ChildRunId(lineage.Original);
        if (!await RunSegments.ExistsAsync(store, child, cancellationToken).ConfigureAwait(false))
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
                controls.Epoch, now, runKey, StateAddress.Of(runKey, state.Span), definition.Capabilities, [.. seed.Chain, Delegator.Of(seed, lineage)]);
            var subject = AgentRuns.Subject(childSeed, null, null);
            var decision = AgentControlRules.Decide(ControlPoint.ChildStart, subject, controls.Active);
            if (AgentControlRules.HoldOf(ControlPoint.ChildStart, subject, controls.Active) is { } hold)
            {
                return new ChildStart.Held(hold.Reason, hold.ControlId);
            }
            if (decision.Mode != AgentControlMode.Proceed)
            {
                return new ChildStart.Refused($"The controls refused the child's start. {string.Join(" ", decision.Reasons)}");
            }
            var rawSeed = JsonSerializer.SerializeToUtf8Bytes(childSeed, AgentJson.Default.AgentSeed);
            var root = new NewJob(entropy.NewRootSlotId(), AgentSlot.WireName, AgentSlot.Payload(null, rawSeed), catalog.Queue, now)
            {
                Tags = AgentRuns.Tags(childSeed),
            };
            var started = await ((IRunIndexStore)store).StartRunAsync(
                new WorkflowDefinition { WorkflowId = child, Name = definition.Name, Members = [root] },
                now, childSeed.Input.Bytes, state, AgentRuns.IndexRows(childSeed),
                [.. agent.RunBudgets.Select(budget => BudgetRules.Own(child, child, budget))], AgentRunSummaries.Started(childSeed),
                cancellationToken: cancellationToken).ConfigureAwait(false);
            if (started is not (WorkflowEnqueueResult.Ok or WorkflowEnqueueResult.DuplicateWorkflow))
            {
                throw new InvalidOperationException($"Agent run {seed.RunId}: starting child run {child} returned {started}.");
            }
        }
        var watchedAt = clock.GetUtcNow();
        await store.EnqueueAsync(AgentChildWatch.First(child, seed.RunId, catalog.Queue, watchedAt), watchedAt, cancellationToken: cancellationToken)
            .ConfigureAwait(false);
        return new ChildStart.Started();
    }

    /// <summary>
    /// Enqueues a probe of this child run's end, a few seconds on, after an attempt of one of its slots failed or
    /// found the run ended, so the run above it learns of the end without waiting for the watch.
    /// </summary>
    private async ValueTask ProbeChildEndAsync(IJobStore store, AgentSeed seed, JobContext context, DateTimeOffset now)
    {
        if (seed.Chain.Count > 0)
        {
            await store.EnqueueAsync(
                AgentChildWatch.ProbeAfter(seed.RunId, seed.Chain[^1].RunId, context.JobId, context.Attempt, catalog.Queue, now), now,
                cancellationToken: CancellationToken.None).ConfigureAwait(false);
        }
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

    /// <summary>What a child start did: started the child, held this run under a control, or was refused.</summary>
    private abstract record ChildStart
    {
        public sealed record Started : ChildStart;

        public sealed record Held(HoldReason Reason, Guid ControlId) : ChildStart;

        public sealed record Refused(string Reason) : ChildStart;
    }
}
