using System.Text.Json;
using BackWave.Jobs;
using BackWave.Operations;
using BackWave.Storage;

namespace BackWave.Pro.Agents;

/// <summary>
/// The payload of an <c>agent-control-sweep</c> job: one pass of a control over the runs in its scope. A
/// cancel pass cancels each run. A pass of a run or execution drain wakes the run's waiting slots, so the
/// next one reads the drain at its start and ends the run as drained. The control's apply enqueues the first
/// pass in its own transaction, due at once for a cancel and <see cref="AgentControlSnapshot.MaxAge"/> later
/// for a drain, when every process reads the drain. The first pass enqueues the second at least
/// <see cref="AgentControlSnapshot.MaxAge"/> after it, so a run that started or held while the first pass
/// paged is caught by the second.
/// </summary>
/// <param name="ControlId">The cancel or drain control.</param>
/// <param name="Pass">1 or 2.</param>
internal sealed record AgentControlSweep(Guid ControlId, int Pass)
{
    public const string WireName = "agent-control-sweep";

    private const int PageSize = 100;

    /// <summary>
    /// The first pass of <paramref name="request"/>, with an id derived from the control, or null when the
    /// control needs no sweep.
    /// </summary>
    public static NewJob? First(AgentControlRequest request, string queue, DateTimeOffset now) => request switch
    {
        { Verb: ControlVerb.Cancel } => First(request.ControlId, queue, now),
        { Verb: ControlVerb.Drain, Scope: { Kind: ControlScopeKind.Level, Key: ControlLevels.Run or ControlLevels.Execution } }
            => First(request.ControlId, queue, now + AgentControlSnapshot.MaxAge),
        _ => null,
    };

    /// <summary>The first pass of <paramref name="controlId"/>, due at <paramref name="due"/>, with an id derived from the control.</summary>
    public static NewJob First(Guid controlId, string queue, DateTimeOffset due)
        => new(LineageIds.Derive(controlId, "sweep"), WireName, Payload(new AgentControlSweep(controlId, 1)), queue, due);

    public static byte[] Payload(AgentControlSweep sweep) => JsonSerializer.SerializeToUtf8Bytes(sweep, AgentJson.Default.AgentControlSweep);

    /// <summary>
    /// Sweeps the control's scope, unless the control was lifted. A cancel cancels every run in the scope, or
    /// the one slot of an execution: a run cancel marks the run's workflow and cancels each member that has
    /// not ended, a waiting successor too. A drain moves every waiting slot of the run, or every waiting slot
    /// that continues from the execution, to now.
    /// </summary>
    public async Task RunAsync(JobContext context, string queue, CancellationToken cancellationToken)
    {
        var store = context.Store ?? throw new InvalidOperationException("A control sweep runs only on a handler-execution context.");
        var clock = context.Clock ?? TimeProvider.System;
        if (await ((IAgentControlStore)store).GetControlAsync(ControlId, cancellationToken).ConfigureAwait(false) is not { LiftedAt: null } control)
        {
            return;
        }

        var @operator = new BackWaveOperator(store, clock);
        var scope = AgentControlScope.Of(control);
        if (scope.IndexRow is not { } index)
        {
            var execution = Guid.Parse(scope.Value);
            if (control.Verb == ControlVerb.Drain)
            {
                if (await store.GetJobAsync(execution, cancellationToken).ConfigureAwait(false) is { WorkflowId: { } workflowId })
                {
                    await WakeAsync(@operator, workflowId, execution, control.Actor, cancellationToken).ConfigureAwait(false);
                }
            }
            else
            {
                await @operator.CancelJobAsync(execution, control.Actor, cancellationToken: cancellationToken).ConfigureAwait(false);
            }
        }
        else
        {
            Guid? after = null;
            while (await ((IRunIndexStore)store).FindRunsAsync(index.Key, index.Value, after, PageSize, cancellationToken).ConfigureAwait(false)
                   is { Count: > 0 } page)
            {
                foreach (var run in page)
                {
                    if (control.Verb == ControlVerb.Drain)
                    {
                        await WakeAsync(@operator, run, null, control.Actor, cancellationToken).ConfigureAwait(false);
                    }
                    else
                    {
                        await @operator.CancelWorkflowAsync(run, control.Actor, cancellationToken: cancellationToken).ConfigureAwait(false);
                    }
                }
                after = page[^1];
            }
        }

        if (Pass == 1)
        {
            var now = clock.GetUtcNow();
            var due = (now > control.CreatedAt ? now : control.CreatedAt) + AgentControlSnapshot.MaxAge;
            await store.EnqueueAsync(
                new NewJob(LineageIds.Derive(context.JobId, "second"), WireName, Payload(this with { Pass = 2 }), queue, due), now,
                cancellationToken: cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Moves to now every slot of <paramref name="workflowId"/> that waits for a later due time, or, for an
    /// execution, every such slot that continues from it. A slot that already runs or ended is left alone.
    /// </summary>
    private static async ValueTask WakeAsync(
        BackWaveOperator @operator, Guid workflowId, Guid? execution, string actor, CancellationToken cancellationToken)
    {
        if (await @operator.Store.GetWorkflowAsync(workflowId, cancellationToken).ConfigureAwait(false) is not { } graph)
        {
            return;
        }
        var now = @operator.Clock.GetUtcNow();
        var continuing = execution is { } from ? graph.Edges.Where(e => e.Parent == from).Select(e => e.Child).ToHashSet() : null;
        foreach (var member in graph.Members)
        {
            if (member.State is JobState.Scheduled or JobState.AwaitingParent && member.DueTime > now
                && (continuing is null || continuing.Contains(member.JobId)))
            {
                await @operator.RescheduleAsync(member.JobId, now, actor, now: now, cancellationToken: cancellationToken).ConfigureAwait(false);
            }
        }
    }
}
