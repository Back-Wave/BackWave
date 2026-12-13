using System.Text.Json;
using BackWave.Jobs;
using BackWave.Operations;
using BackWave.Storage;

namespace BackWave.Pro.Agents;

/// <summary>
/// The payload of an <c>agent-control-sweep</c> job: one pass of a cancel control over the runs in its scope.
/// The control's apply enqueues the first pass in its own transaction. The first pass enqueues the second at
/// least <see cref="AgentControlSnapshot.MaxAge"/> after the control committed, so a run that started while
/// the first pass paged is caught by the second.
/// </summary>
/// <param name="ControlId">The cancel control.</param>
/// <param name="Pass">1 or 2.</param>
internal sealed record AgentControlSweep(Guid ControlId, int Pass)
{
    public const string WireName = "agent-control-sweep";

    private const int PageSize = 100;

    /// <summary>The first pass of <paramref name="controlId"/>, due at <paramref name="now"/>, with an id derived from the control.</summary>
    public static NewJob First(Guid controlId, string queue, DateTimeOffset now)
        => new(LineageIds.Derive(controlId, "sweep"), WireName, Payload(new AgentControlSweep(controlId, 1)), queue, now);

    public static byte[] Payload(AgentControlSweep sweep) => JsonSerializer.SerializeToUtf8Bytes(sweep, AgentJson.Default.AgentControlSweep);

    /// <summary>
    /// Cancels every run in the control's scope, or the one slot of an execution, unless the control was
    /// lifted. A run cancel marks the run's workflow and cancels each member that has not ended, a waiting
    /// successor too.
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
            await @operator.CancelJobAsync(Guid.Parse(scope.Value), control.Actor, cancellationToken: cancellationToken).ConfigureAwait(false);
        }
        else
        {
            Guid? after = null;
            while (await ((IRunIndexStore)store).FindRunsAsync(index.Key, index.Value, after, PageSize, cancellationToken).ConfigureAwait(false)
                   is { Count: > 0 } page)
            {
                foreach (var run in page)
                {
                    await @operator.CancelWorkflowAsync(run, control.Actor, cancellationToken: cancellationToken).ConfigureAwait(false);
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
}
