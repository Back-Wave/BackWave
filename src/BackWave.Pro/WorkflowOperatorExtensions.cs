using BackWave.Operations;
using BackWave.Storage;

namespace BackWave.Pro;

/// <summary>
/// The outcome of cancelling a whole workflow. Reports whether the workflow existed and, of its
/// members that were still running when cancellation fanned out, how many were cancelled immediately
/// versus asked to stop cooperatively. Members that had already finished are not counted.
/// </summary>
/// <param name="Found">True when a workflow with the given id existed; false means nothing was cancelled.</param>
/// <param name="CancelledImmediately">How many still-pending members were cancelled outright.</param>
/// <param name="CancellationRequested">How many running (leased) members were asked to stop cooperatively and will cancel when their handler next checks for it.</param>
public sealed record WorkflowCancelResult(bool Found, int CancelledImmediately, int CancellationRequested)
{
    /// <summary>No workflow with the given id existed — nothing was cancelled.</summary>
    public static readonly WorkflowCancelResult NotFound = new(Found: false, 0, 0);

    /// <summary>
    /// Why the cancel was refused, or null when it was not. A refused cancel changes nothing and records nothing.
    /// The cancel of a workflow of a BackWave Agents run is refused: only a Cancel control ends a run.
    /// </summary>
    public string? Refusal { get; init; }
}

/// <summary>
/// The BackWave Pro workflow-cancel operator action, attached to the base operator. With the
/// BackWave Pro package referenced, this lights up on the same operator used for single-job actions.
/// Cancelling workflows is a Pro feature: referencing the package is the entire boundary, and the
/// license state never changes whether it runs.
/// </summary>
public static class WorkflowOperatorExtensions
{
    /// <summary>
    /// Cancels a whole workflow. It first marks the workflow as cancelled, so the store rejects every
    /// later append to it, then cancels each member that is still running. Members that have already
    /// finished are left untouched. Each per-member cancel is recorded against the acting operator.
    /// Because an operator cancel produces no failed members, the workflow's derived status reads as
    /// cancelled rather than failed. A running member cancels cooperatively, exactly as a single-job
    /// cancel does, and an append it makes after the mark fails. The cancel of a workflow of a BackWave Agents
    /// run is refused, with <see cref="WorkflowCancelResult.Refusal"/> set: a run ends only by a Cancel control,
    /// which <see cref="Agents.AgentOperator.ApplyControlAsync"/> applies after its gate allows it, and which the
    /// governance audit trail records.
    /// </summary>
    /// <param name="operator">The operator surface the cancellation is applied through.</param>
    /// <param name="workflowId">The id of the workflow to cancel.</param>
    /// <param name="actor">The acting operator's identity, recorded in the audit log for each member cancelled.</param>
    /// <param name="now">The instant to stamp the actions with. Defaults to the current instant.</param>
    /// <param name="cancellationToken">Cancels the request.</param>
    /// <returns>
    /// Whether the workflow existed and how many members were cancelled immediately versus asked to stop cooperatively,
    /// or why the cancel was refused.
    /// </returns>
    /// <exception cref="NotSupportedException">The operator's store does not implement the workflow cancel mark.</exception>
    public static async ValueTask<WorkflowCancelResult> CancelWorkflowAsync(
        this BackWaveOperator @operator,
        Guid workflowId,
        string actor,
        DateTimeOffset? now = null,
        CancellationToken cancellationToken = default)
    {
        if (@operator.Store is IRunIndexStore)
        {
            // A run publishes the id of its next segment before it creates it, and a segment's index rows commit with
            // it, so a workflow read as absent is not cancelled even when it commits before the cancel would run.
            if (await @operator.Store.GetWorkflowAsync(workflowId, cancellationToken).ConfigureAwait(false) is null)
            {
                return WorkflowCancelResult.NotFound;
            }
            if (await @operator.CancelRefusalAsync(workflowId, cancellationToken).ConfigureAwait(false) is { } refusal)
            {
                return new WorkflowCancelResult(Found: true, 0, 0) { Refusal = refusal };
            }
        }
        return await @operator.CancelWorkflowMembersAsync(workflowId, actor, now, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Why a cancel of <paramref name="workflowId"/> is refused, or null when it is not: a workflow that the store
    /// indexes under <see cref="RunAttribute.RunKey"/> is a segment of a BackWave Agents run.
    /// </summary>
    internal static async ValueTask<string?> CancelRefusalAsync(this BackWaveOperator @operator, Guid workflowId, CancellationToken cancellationToken)
        => @operator.Store is IRunIndexStore runs
           && (await runs.GetRunAttributesAsync(workflowId, cancellationToken).ConfigureAwait(false))
               .FirstOrDefault(row => row.Key == RunAttribute.RunKey) is { } run
            ? $"The workflow belongs to BackWave Agents run {run.Value}, which only a Cancel control ends. Apply one with "
              + $"AgentOperator.ApplyControlAsync and AgentControlScope.Run({run.Value}): it asks the Cancel gate and records the change "
              + "in the governance audit trail."
            : null;

    /// <summary>The cancel without the refusal of a run.</summary>
    internal static async ValueTask<WorkflowCancelResult> CancelWorkflowMembersAsync(
        this BackWaveOperator @operator, Guid workflowId, string actor, DateTimeOffset? now, CancellationToken cancellationToken)
    {
        var instant = now ?? @operator.Clock.GetUtcNow();
        if (!await @operator.Store.MarkWorkflowCancelledAsync(workflowId, instant, cancellationToken).ConfigureAwait(false))
        {
            return WorkflowCancelResult.NotFound;
        }
        return await @operator.CancelLiveMembersAsync(workflowId, actor, instant, cancellationToken).ConfigureAwait(false);
    }

    internal static async ValueTask<ControlCancelResult> MarkWhileActiveThenCancelAsync(
        this BackWaveOperator @operator, Guid controlId, Guid workflowId, string actor, CancellationToken cancellationToken)
    {
        var now = @operator.Clock.GetUtcNow();
        var marked = await ((IAgentControlStore)@operator.Store).MarkWorkflowCancelledWhileActiveAsync(controlId, workflowId, now, cancellationToken)
            .ConfigureAwait(false);
        if (marked == ControlCancelResult.Cancelled)
        {
            await @operator.CancelLiveMembersAsync(workflowId, actor, now, cancellationToken).ConfigureAwait(false);
        }
        return marked;
    }

    private static async ValueTask<WorkflowCancelResult> CancelLiveMembersAsync(
        this BackWaveOperator @operator, Guid workflowId, string actor, DateTimeOffset instant, CancellationToken cancellationToken)
    {
        // A member that terminates between the read and its cancel comes back NotCancellable and is
        // counted as neither.
        var graph = await @operator.Store.GetWorkflowAsync(workflowId, cancellationToken).ConfigureAwait(false);
        if (graph is null)
        {
            return WorkflowCancelResult.NotFound;
        }

        var cancelledImmediately = 0;
        var cancellationRequested = 0;
        foreach (var member in graph.Members)
        {
            if (member.State.IsTerminal())
            {
                continue;
            }
            var result = await @operator.Store.CancelJobAsync(member.JobId, actor, instant, cancellationToken).ConfigureAwait(false);
            if (result == CancelResult.CancelledImmediately)
            {
                cancelledImmediately++;
            }
            else if (result == CancelResult.CancellationRequested)
            {
                cancellationRequested++;
            }
        }

        return new WorkflowCancelResult(Found: true, cancelledImmediately, cancellationRequested);
    }
}
