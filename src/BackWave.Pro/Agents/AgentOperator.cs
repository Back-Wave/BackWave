using System.Diagnostics;
using System.Text;
using System.Text.Json;
using BackWave.Operations;
using BackWave.Storage;
using Microsoft.Extensions.DependencyInjection;

namespace BackWave.Pro.Agents;

/// <summary>
/// The operator controls of BackWave Agents: apply and lift a control, release a quarantine, rerun a node
/// execution or every in-flight execution of a run, list the active controls, explain what holds a run, ask
/// whether a drained scope is empty, read the governance audit trail, and list and remove its exporters. Every
/// apply and lift writes a <see cref="GovernanceRecordKind.ControlChange"/> record. Get it with
/// <c>operator.Agents(services)</c> or from DI. Every call first asks the gate that <see cref="AgentsBuilder.Controls"/> sets for it, and a call whose gate is not
/// set is denied.
/// <para>
/// What each verb does to a run in its scope: a cancel ends it. A quarantine freezes it and a disable pauses
/// it at its next node start, until a release or a lift; signals posted meanwhile wait in its inbox. A drain
/// refuses new starts. A drain of a deployment, a definition, a scope attribute, or everything lets the runs
/// that already started run to their end, waiting runs included; only a drain of one run or one execution
/// ends a running or waiting run, as Drained. A revoke takes a capability away. A control at capability scope
/// takes that capability away and never pauses a run.
/// </para>
/// </summary>
public sealed class AgentOperator
{
    private const int PageSize = 100;

    private readonly IJobStore _store;
    private readonly IAgentControlStore _controls;
    private readonly IGovernanceAuditStore _audit;
    private readonly TimeProvider _clock;
    private readonly AgentCatalog _catalog;

    internal AgentOperator(IJobStore store, TimeProvider clock, AgentCatalog catalog)
    {
        _store = store;
        _controls = AgentCatalog.HasCapabilities(store) ? (IAgentControlStore)store : throw AgentCatalog.MissingCapability(store);
        _audit = (IGovernanceAuditStore)store;
        _clock = clock;
        _catalog = catalog;
    }

    /// <summary>
    /// Applies a control. It holds at every node start in this process at once, and in every process within
    /// 5 seconds; a run start reads it at once. A cancel also enqueues the sweep that cancels every run in
    /// its scope, twice, the second pass at least 5 seconds after the first. A drain of a run or an execution
    /// enqueues the sweep that wakes the run's waiting slots, from 5 seconds on, so the next one ends the run
    /// as drained. A quarantine also holds governance records from the purge until one full retention window
    /// after its release: those of every run in its scope, of the run of an execution, or, at capability scope,
    /// every record of the capability. A control on an execution names the execution's run in its
    /// <see cref="GovernanceRecordKind.ControlChange"/> records, and keeps the child run that the execution's slot
    /// starts or waits on, so it reaches that child however often a control held the slot. The run comes from the
    /// execution's job, or from <see cref="AgentControlRequest.RunId"/> for an execution that has no job yet, such as
    /// a fan-out's branch or join that <see cref="AgentRun.Pending"/> lists. Applying the same request again changes
    /// nothing, also after the execution's job is purged.
    /// </summary>
    /// <param name="request">The control.</param>
    /// <param name="cancellationToken">Cancels the request.</param>
    /// <returns>
    /// The control as stored. Once an hour, every process deletes the run and execution controls whose run does not
    /// exist or is gone, and that cleanup can run between the apply and the read of the stored control. Then a
    /// request that repeats a stored control returns the control as stored before the apply. Any other request
    /// returns the control as this call applied it, created at the time of the apply, with the control epoch read
    /// after the apply. That epoch is later than the one the apply moved to when another control was applied meanwhile.
    /// </returns>
    /// <exception cref="UnauthorizedAccessException">The verb's gate denied the request, or is not set.</exception>
    /// <exception cref="ArgumentException">
    /// <see cref="AgentControlRequest.Capability"/> is set for a verb other than revoke, or for a capability scope;
    /// <see cref="AgentControlRequest.RunId"/> is set for a scope other than <see cref="AgentControlScope.Execution"/>;
    /// or, for a new control on an execution, no job has the execution id and <see cref="AgentControlRequest.RunId"/>
    /// is null or names a run that does not exist, or the job exists and is not a slot of the run that
    /// <see cref="AgentControlRequest.RunId"/> names. Nothing is written.
    /// </exception>
    /// <exception cref="InvalidOperationException">
    /// A control with the request's id and other content exists, such as one that names another run.
    /// </exception>
    public async ValueTask<AgentControl> ApplyControlAsync(AgentControlRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.Capability is not null
            && (request.Verb != ControlVerb.Revoke || request.Scope is { Kind: ControlScopeKind.Level, Key: ControlLevels.Capability }))
        {
            throw new ArgumentException(
                "A control names a capability only for a revoke below the capability level. A capability scope names its capability itself.",
                nameof(request));
        }
        if (request.RunId is not null && request.Scope is not { Kind: ControlScopeKind.Level, Key: ControlLevels.Execution })
        {
            throw new ArgumentException(
                $"A control names a run only at the execution level; its scope is {request.Scope}. A run scope names its run itself.", nameof(request));
        }
        await _catalog.Controls.AuthorizeAsync(new AgentOperatorRequest.Apply(request), cancellationToken).ConfigureAwait(false);

        var now = _clock.GetUtcNow();
        var stored = await _controls.GetControlAsync(request.ControlId, cancellationToken).ConfigureAwait(false);
        var (runId, auditHold) = stored is not null
            ? (request.RunId ?? stored.RunId, stored.AuditHold)
            : await AuditScopeOfAsync(request, cancellationToken).ConfigureAwait(false);
        var childRunId = stored is not null ? stored.ChildRunId : await ChildOfAsync(request, cancellationToken).ConfigureAwait(false);
        var control = new NewControl
        {
            ControlId = request.ControlId,
            ScopeKind = request.Scope.Kind,
            ScopeKey = request.Scope.Key,
            ScopeValue = request.Scope.Value,
            Verb = request.Verb,
            Capability = request.Capability,
            Actor = request.Actor,
            Reason = request.Reason,
            AuditHold = auditHold,
            RunId = request.Scope is { Kind: ControlScopeKind.Level, Key: ControlLevels.Execution } ? runId : null,
            ChildRunId = childRunId,
        };
        var sweep = AgentControlSweep.First(request, _catalog.Queue, now);
        var applied = await _controls.ApplyControlAsync(control, sweep, now, cancellationToken: cancellationToken).ConfigureAwait(false);
        var epoch = await _controls.ReadControlEpochAsync(cancellationToken).ConfigureAwait(false);
        AgentControlSnapshot.For(_controls).Invalidate(epoch);
        if (applied == ControlApplyResult.Conflict)
        {
            throw new InvalidOperationException($"Control {request.ControlId} already exists with other content.");
        }
        var read = await _controls.GetControlAsync(request.ControlId, cancellationToken).ConfigureAwait(false)
            ?? (applied == ControlApplyResult.AlreadyPresent ? stored : null);
        return read is not null ? AgentControl.Of(read) : AgentControl.Of(control, now, epoch);
    }

    /// <summary>
    /// Lifts a disable, a drain, or a cancel. The lift of a disable enqueues, in its own transaction, the sweep
    /// that moves the held slot of every run the disable paused to now, so each run resumes once, also when
    /// this process stops after the lift; a run that paused while the lift committed resumes itself. A lifted
    /// scope cancel stops refusing new starts, and runs it cancelled stay cancelled. A long run rolls over into a
    /// new segment after <see cref="AgentLimits.NodesPerSegment"/> node executions (<see cref="AgentRun.Segments"/>).
    /// The sweep of a cancel marks each segment of each run it reaches (for an execution cancel, each child run its
    /// slots started), and a mark holds only its own segment. After the lift, the sweep marks no new segment. A run
    /// whose current segment it marked before the lift ends cancelled, also when a sweep attempt fails and its retry
    /// runs after the lift. A run that rolled over after the sweep read its segments, and before the sweep marked the
    /// one it left, is not held by that mark. It ends cancelled only when one of its node starts reads the cancel,
    /// which a node start can still do up to 5 seconds after the lift, or when a pass of the sweep, or a retry of
    /// one, marks its new segment before the lift commits. Otherwise it goes on to its own end. A run that started while the cancel committed marks
    /// itself cancelled through its start when its start's check runs before the lift. If the starting process stops
    /// or fails after that mark and before it cancels the run's due slot, and the lift commits before that slot
    /// starts and before a pass of the cancel's sweep cancels it, that slot's node can run once. If the run goes on, its next step is refused
    /// and the run ends cancelled; if that node ends the run, the run keeps that end. A child run that the sweep had not
    /// reached goes on. In a scope that holds a child run and its parent, such as an attribute, the sweep can cancel
    /// the child first: the parent then goes on and reads the child's end as cancelled. Lifting a control that is already lifted changes nothing. If the
    /// resume sweep, an <c>agent-control-sweep</c> job, dead-letters, requeue it with
    /// <see cref="BackWaveOperator.RequeueAsync"/>.
    /// </summary>
    /// <param name="controlId">The control to lift.</param>
    /// <param name="actor">Who lifts it.</param>
    /// <param name="cancellationToken">Cancels the request.</param>
    /// <returns>Whether the control was lifted, was already lifted, or does not exist.</returns>
    /// <exception cref="UnauthorizedAccessException">
    /// The gate of the control's verb denied the request, or is not set. For an unknown id, the view gate decides.
    /// </exception>
    /// <exception cref="InvalidOperationException">
    /// The control is a revoke, which is never lifted, or a quarantine, which only <see cref="ReleaseQuarantineAsync"/>
    /// or <see cref="EndControlAsync"/> ends.
    /// </exception>
    public async ValueTask<ControlLiftResult> LiftControlAsync(Guid controlId, string actor, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(actor);
        if (await _controls.GetControlAsync(controlId, cancellationToken).ConfigureAwait(false) is not { } row)
        {
            await _catalog.Controls.AuthorizeAsync(new AgentOperatorRequest.Lift(controlId, null, actor), cancellationToken).ConfigureAwait(false);
            return ControlLiftResult.NotFound;
        }
        var control = AgentControl.Of(row);
        await _catalog.Controls.AuthorizeAsync(new AgentOperatorRequest.Lift(controlId, control, actor), cancellationToken).ConfigureAwait(false);
        if (row.Verb is ControlVerb.Revoke or ControlVerb.Quarantine)
        {
            throw new InvalidOperationException(
                $"Control {controlId} is a {row.Verb}, which is never lifted. A revoke ends only with a new grant, and a quarantine only with ReleaseQuarantineAsync or EndControlAsync.");
        }
        var now = _clock.GetUtcNow();
        var resume = row.Verb == ControlVerb.Disable ? AgentControlSweep.ResumePass(controlId, _catalog.Queue, now) : null;
        var lifted = await _controls.LiftControlAsync(controlId, actor, resume, now, cancellationToken: cancellationToken).ConfigureAwait(false);
        AgentControlSnapshot.For(_controls).Invalidate(await _controls.ReadControlEpochAsync(cancellationToken).ConfigureAwait(false));
        return lifted;
    }

    /// <summary>
    /// Ends a quarantine: lifts it and enqueues, in the same transaction, the sweep that moves the held slot of
    /// every run it froze to now, so each run resumes once, also when this process stops after the release.
    /// Each run then takes the signals posted meanwhile, in order, while they have not expired
    /// (<see cref="AgentsBuilder.SignalRetention"/>). A run that froze while the release committed resumes
    /// itself. Releasing a quarantine that is already released changes nothing. Only this call, or
    /// <see cref="EndControlAsync"/>, ends a quarantine.
    /// If the resume sweep, an <c>agent-control-sweep</c> job, dead-letters, requeue it with
    /// <see cref="BackWaveOperator.RequeueAsync"/>.
    /// </summary>
    /// <param name="controlId">The quarantine to release.</param>
    /// <param name="actor">Who releases it.</param>
    /// <param name="cancellationToken">Cancels the request.</param>
    /// <returns>Whether the quarantine was released, was already released, or does not exist.</returns>
    /// <exception cref="UnauthorizedAccessException">
    /// The <see cref="AgentControlGates.AuthorizeRelease"/> gate denied the request, or is not set. The gate
    /// that applies a quarantine never allows its release.
    /// </exception>
    /// <exception cref="InvalidOperationException">The control is not a quarantine.</exception>
    public async ValueTask<ControlLiftResult> ReleaseQuarantineAsync(Guid controlId, string actor, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(actor);
        var row = await _controls.GetControlAsync(controlId, cancellationToken).ConfigureAwait(false);
        await _catalog.Controls.AuthorizeAsync(
            new AgentOperatorRequest.Release(controlId, row is null ? null : AgentControl.Of(row), actor), cancellationToken).ConfigureAwait(false);
        if (row is null)
        {
            return ControlLiftResult.NotFound;
        }
        if (row.Verb != ControlVerb.Quarantine)
        {
            throw new InvalidOperationException($"Control {controlId} is a {row.Verb}, not a quarantine. Lift it with LiftControlAsync or EndControlAsync.");
        }
        var now = _clock.GetUtcNow();
        var released = await _controls.LiftControlAsync(controlId, actor, AgentControlSweep.ResumePass(controlId, _catalog.Queue, now), now, cancellationToken: cancellationToken)
            .ConfigureAwait(false);
        AgentControlSnapshot.For(_controls).Invalidate(await _controls.ReadControlEpochAsync(cancellationToken).ConfigureAwait(false));
        return released;
    }

    /// <summary>
    /// Ends a control by lifting it or, for a quarantine, releasing it, so the caller need not know its verb: it
    /// releases a quarantine as <see cref="ReleaseQuarantineAsync"/> does, and lifts a disable, a drain, or a
    /// cancel as <see cref="LiftControlAsync"/> does. Each asks the gate its own call asks, so ending a quarantine still
    /// needs <see cref="AgentControlGates.AuthorizeRelease"/>.
    /// </summary>
    /// <param name="controlId">The control to end.</param>
    /// <param name="actor">Who ends it.</param>
    /// <param name="cancellationToken">Cancels the request.</param>
    /// <returns>Whether the control was ended, had already ended, or does not exist.</returns>
    /// <exception cref="UnauthorizedAccessException">
    /// The gate for the control's verb, or <see cref="AgentControlGates.AuthorizeRelease"/> for a quarantine, denied
    /// the request or is not set. For an unknown id, the view gate decides.
    /// </exception>
    /// <exception cref="InvalidOperationException">The control is a revoke, which never ends.</exception>
    public async ValueTask<ControlLiftResult> EndControlAsync(Guid controlId, string actor, CancellationToken cancellationToken = default)
        => (await _controls.GetControlAsync(controlId, cancellationToken).ConfigureAwait(false))?.Verb == ControlVerb.Quarantine
            ? await ReleaseQuarantineAsync(controlId, actor, cancellationToken).ConfigureAwait(false)
            : await LiftControlAsync(controlId, actor, cancellationToken).ConfigureAwait(false);

    /// <summary>
    /// Reruns one node execution: records the request, appends the execution's rerun slot, which waits for it to
    /// end, and cancels it cooperatively. When it ends cancelled or failed, the rerun runs its node again from the
    /// same checkpoint, with a fresh attempt budget, as a new execution linked to it. When it ignores the cancel
    /// and succeeds, the run goes on from its output and the rerun does nothing, and every effect the execution
    /// proposed is denied with reason code <c>rerun-requested</c>. That denial is permanent: a later approval or a
    /// lifted hold never sends the effect. Every execution control on the execution applies to its rerun too, as
    /// <see cref="AgentControlScope.Execution"/> says: a cancel or a revoke of an ended execution does not reach a
    /// rerun that the run reaches only past a delay, a signal wait, or a child wait after it, and a drain, a disable,
    /// or a quarantine does. Every verb on an execution inside a wait reaches each later slot of that wait. An execution in a segment the run rolled over from is refused, as
    /// <see cref="AgentRerunOutcome.SegmentClosed"/>. A cancel, a quarantine, or a drain that covers the node
    /// refuses the request and changes nothing; under a disable the rerun holds, and under a revoke it runs as any node start does. Each operator's request and the
    /// resolution each write a governance record. Asking again returns the same result and appends nothing.
    /// </summary>
    /// <param name="executionId">The execution, as <see cref="AgentNodeExecution.ExecutionId"/> reports it.</param>
    /// <param name="actor">Who asks.</param>
    /// <param name="reason">Why.</param>
    /// <param name="cancellationToken">Cancels the request.</param>
    /// <returns>What the request did.</returns>
    /// <exception cref="UnauthorizedAccessException">The <see cref="AgentControlGates.AuthorizeRerun"/> gate denied the request, or is not set.</exception>
    /// <exception cref="ArgumentException">
    /// <paramref name="actor"/> is empty or longer than the store's governance text bound, or <paramref name="reason"/>
    /// is empty or larger than its governance detail bound.
    /// </exception>
    /// <exception cref="InvalidOperationException">
    /// This host does not register the run's agent with <c>UseAgents</c>, so it cannot tell what the execution runs.
    /// Nothing is recorded, appended, or cancelled.
    /// </exception>
    public async ValueTask<AgentRerunResult> RerunAsync(Guid executionId, string actor, string reason, CancellationToken cancellationToken = default)
    {
        RequireRerunText(actor, reason);
        await _catalog.Controls.AuthorizeAsync(new AgentOperatorRequest.Rerun(executionId, actor, reason), cancellationToken).ConfigureAwait(false);
        return await RerunOneAsync(executionId, actor, reason, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Reruns every in-flight node execution of a run, as <see cref="RerunAsync"/> does for one: each slot that
    /// runs, or waits to retry after a failed attempt.
    /// </summary>
    /// <param name="runId">The run.</param>
    /// <param name="actor">Who asks.</param>
    /// <param name="reason">Why.</param>
    /// <param name="cancellationToken">Cancels the request.</param>
    /// <returns>One result per in-flight execution; empty when the run has none or does not exist.</returns>
    /// <exception cref="UnauthorizedAccessException">The <see cref="AgentControlGates.AuthorizeRerun"/> gate denied the request, or is not set.</exception>
    /// <exception cref="ArgumentException">As for <see cref="RerunAsync"/>.</exception>
    /// <exception cref="InvalidOperationException">As for <see cref="RerunAsync"/>.</exception>
    public async ValueTask<IReadOnlyList<AgentRerunResult>> RerunRunAsync(Guid runId, string actor, string reason, CancellationToken cancellationToken = default)
    {
        RequireRerunText(actor, reason);
        await _catalog.Controls.AuthorizeAsync(new AgentOperatorRequest.RerunRun(runId, actor, reason), cancellationToken).ConfigureAwait(false);
        if (await _store.GetWorkflowAsync(await RunSegments.CurrentAsync(_store, runId, cancellationToken).ConfigureAwait(false), cancellationToken)
                .ConfigureAwait(false) is not { } graph)
        {
            return [];
        }
        var results = new List<AgentRerunResult>();
        foreach (var member in graph.Members.Where(m => m.WireName == AgentSlot.WireName
                     && (m.State == JobState.Leased || m is { State: JobState.Scheduled, Attempt: >= 1 })))
        {
            results.Add(await RerunOneAsync(member.JobId, actor, reason, cancellationToken).ConfigureAwait(false));
        }
        return results;
    }

    /// <summary>
    /// Reruns one execution after the gate allowed it. A rerun that exists already is requested again, which
    /// changes nothing that is done. The request is recorded before the rerun slot is appended, and the slot
    /// before the execution is cancelled, so a stop between two steps never leaves a rerun without its request
    /// record, or the execution cancelled without its rerun.
    /// </summary>
    private async ValueTask<AgentRerunResult> RerunOneAsync(Guid executionId, string actor, string reason, CancellationToken cancellationToken)
    {
        if (await _store.GetJobAsync(executionId, cancellationToken).ConfigureAwait(false) is not { WireName: AgentSlot.WireName, WorkflowId: { } workflowId } target)
        {
            return new AgentRerunResult(executionId, AgentRerunOutcome.NotFound, Reason: $"No slot of an agent run has id {executionId}.");
        }
        var seed = JsonSerializer.Deserialize(AgentSlot.RawSeed(target.Payload), AgentJson.Default.AgentSeed)!;
        var startNode = _catalog.Find(seed.Definition).Definition.StartNode;
        var rerunId = LineageIds.Rerun(executionId);
        if (await _store.GetJobAsync(rerunId, cancellationToken).ConfigureAwait(false) is not null)
        {
            var again = await RecordRequestAsync(seed, workflowId, executionId, rerunId, actor, reason, cancellationToken).ConfigureAwait(false);
            return await CancelAsync(again, seed.RunId, executionId, rerunId, cancellationToken).ConfigureAwait(false);
        }

        var slot = JsonSerializer.Deserialize(target.Payload.Span, AgentJson.Default.AgentSlot)!;
        var work = await WorkOfAsync(executionId, slot, seed, workflowId, startNode, cancellationToken).ConfigureAwait(false);
        var controls = await _controls.ReadControlsAsync(cancellationToken).ConfigureAwait(false);
        var lineage = await AgentSlotRunner.LineageAsync(_store, executionId, slot, target.State, cancellationToken).ConfigureAwait(false);
        var atRequest = AgentControlRules.Decide(
            ControlPoint.NodeStart,
            await AgentSlotRunner.SubjectAsync(
                _store, seed, rerunId, lineage with { Executions = new HashSet<Guid>(lineage.Executions) { rerunId } }, controls.Active, cancellationToken)
                .ConfigureAwait(false),
            controls.Active);
        var now = _clock.GetUtcNow();
        var inClosedSegment = workflowId != await RunSegments.CurrentAsync(_store, seed.RunId, cancellationToken).ConfigureAwait(false);
        switch (RerunRules.Decide(target, inClosedSegment, work, atRequest, lineage.Reruns, _catalog.MaxReruns))
        {
            case AgentRerunOutcome.EndedFirst:
                await _audit.AppendGovernanceRecordsAsync(
                    [
                        AgentGovernance.RerunRequested(seed, workflowId, rerunId, executionId, actor, reason, nameof(CancelResult.NotCancellable)),
                        AgentGovernance.RerunResolved(seed, workflowId, rerunId, executionId, RerunResolution.EndedBeforeRequest, ran: false),
                    ],
                    now, cancellationToken: cancellationToken).ConfigureAwait(false);
                return new AgentRerunResult(
                    executionId, AgentRerunOutcome.EndedFirst, Reason: $"Execution {executionId} succeeded before the request, and the run went on from its output.");
            case AgentRerunOutcome.Requested:
                var request = await RecordRequestAsync(seed, workflowId, executionId, rerunId, actor, reason, cancellationToken).ConfigureAwait(false);
                var appended = await _store.EnqueueWorkflowAsync(
                    new WorkflowDefinition
                    {
                        WorkflowId = workflowId,
                        Members = [AgentRuns.RerunSlot(executionId, slot, AgentSlot.RawSeed(target.Payload), _catalog.Queue, AgentRuns.Tags(seed), now)],
                        IsAppend = true,
                    },
                    now, cancellationToken: cancellationToken).ConfigureAwait(false);
                return appended switch
                {
                    WorkflowEnqueueResult.Ok or WorkflowEnqueueResult.DuplicateMember
                        => await CancelAsync(request, seed.RunId, executionId, rerunId, cancellationToken).ConfigureAwait(false),
                    WorkflowEnqueueResult.WorkflowCancelled => await RefusedAsync(
                        request, new AgentRerunResult(executionId, AgentRerunOutcome.Cancelled, Reason: $"Run {seed.RunId} was cancelled."),
                        cancellationToken).ConfigureAwait(false),
                    WorkflowEnqueueResult.WorkflowNotFound => await RefusedAsync(
                        request, new AgentRerunResult(executionId, AgentRerunOutcome.NotFound, Reason: $"The segment {workflowId} of run {seed.RunId} is gone."),
                        cancellationToken).ConfigureAwait(false),
                    _ => throw new InvalidOperationException($"Agent run {seed.RunId}: appending the rerun of {executionId} returned {appended}."),
                };
            case var refused:
                return new AgentRerunResult(executionId, refused, Reason: RefusalOf(refused, atRequest));
        }
    }

    /// <summary>
    /// Records the actor's request as pending, before its rerun slot is appended, so the rerun slot and the fence
    /// it sets never stand without a record of who asked. Idempotent.
    /// </summary>
    private async ValueTask<GovernanceRecord> RecordRequestAsync(
        AgentSeed seed, Guid workflowId, Guid executionId, Guid rerunId, string actor, string reason, CancellationToken cancellationToken)
    {
        var request = AgentGovernance.RerunRequested(seed, workflowId, rerunId, executionId, actor, reason, AgentGovernance.RerunPending);
        await _audit.AppendGovernanceRecordsAsync([request], _clock.GetUtcNow(), cancellationToken: cancellationToken).ConfigureAwait(false);
        return request;
    }

    /// <summary>Cancels the execution, then completes the pending request with what the cancel did. Both are idempotent.</summary>
    private async ValueTask<AgentRerunResult> CancelAsync(
        GovernanceRecord request, Guid runId, Guid executionId, Guid rerunId, CancellationToken cancellationToken)
    {
        var now = _clock.GetUtcNow();
        var cancel = await _store.CancelJobAsync(executionId, RerunRules.CancelActor, now, cancellationToken).ConfigureAwait(false);
        _catalog.Marks.MarkIfRoom(runId);
        await _audit.AppendGovernanceRecordsAsync([AgentGovernance.RerunRequestOutcome(request, cancel.ToString())], now, cancellationToken: cancellationToken)
            .ConfigureAwait(false);
        return new AgentRerunResult(executionId, AgentRerunOutcome.Requested, rerunId);
    }

    /// <summary>Completes the pending request with the refusal of its append.</summary>
    private async ValueTask<AgentRerunResult> RefusedAsync(GovernanceRecord request, AgentRerunResult refused, CancellationToken cancellationToken)
    {
        await _audit.AppendGovernanceRecordsAsync(
            [AgentGovernance.RerunRequestOutcome(request, refused.Outcome.ToString())], _clock.GetUtcNow(), cancellationToken: cancellationToken).ConfigureAwait(false);
        return refused;
    }

    private static string RefusalOf(AgentRerunOutcome refused, AgentControlDecision atRequest) => refused switch
    {
        AgentRerunOutcome.Cancelled or AgentRerunOutcome.Quarantined when atRequest.Reasons.Count > 0
            => $"The run is held: {string.Join(" ", atRequest.Reasons)}",
        AgentRerunOutcome.Draining => $"A drain covers the node, so its rerun would only end the run drained: {string.Join(" ", atRequest.Reasons)}",
        AgentRerunOutcome.Cancelled => "The execution was cancelled, so its run is cancelled.",
        AgentRerunOutcome.NotStarted => "The execution has not run yet.",
        AgentRerunOutcome.NotRerunnable => "The execution is a fan-out branch, a waiting slot, a start slot, or a pass-through slot, which a rerun cannot repeat.",
        AgentRerunOutcome.SegmentClosed => "The execution is in a segment the run rolled over from, and the run goes on in a later one.",
        _ => "Its lineage reached the rerun limit, AgentsBuilder.MaxReruns.",
    };

    private void RequireRerunText(string actor, string reason)
    {
        ArgumentException.ThrowIfNullOrEmpty(actor);
        ArgumentException.ThrowIfNullOrEmpty(reason);
        if (actor.Length > _store.Bounds.MaxGovernanceTextLength)
        {
            throw new ArgumentException($"The actor is longer than {_store.Bounds.MaxGovernanceTextLength} characters.", nameof(actor));
        }
        if (Encoding.UTF8.GetByteCount(reason) > _store.Bounds.MaxGovernanceDetailBytes)
        {
            throw new ArgumentException($"The reason is larger than {_store.Bounds.MaxGovernanceDetailBytes} bytes in UTF-8.", nameof(reason));
        }
    }

    /// <summary>
    /// Asks the gate that the call of <paramref name="request"/> asks, with the request that call passes it, and does
    /// nothing else: it writes nothing, and it does not check that the call would succeed, so a lift of a revoke can
    /// read true and the lift still refuses it. A lift or a release first reads the control by its id, as the call
    /// does, so its gate sees the stored control and the request's own <c>Control</c> is ignored. Use it to show an
    /// operator only the actions their gates allow.
    /// </summary>
    /// <param name="request">The call or read to ask about, as its gate sees it.</param>
    /// <param name="cancellationToken">Cancels the request.</param>
    /// <returns>True when the gate allows the request; false when it denies it or is not set.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="request"/> is null.</exception>
    /// <example>
    /// <code>
    /// var agentOperator = services.GetRequiredService&lt;AgentOperator&gt;();
    /// var mayRelease = await agentOperator.CanAsync(new AgentOperatorRequest.Release(controlId, null, "alice"));
    /// </code>
    /// </example>
    public async ValueTask<bool> CanAsync(AgentOperatorRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        return (await AskAsync(request, cancellationToken).ConfigureAwait(false)).Allows;
    }

    internal bool ViewGovernanceSet => _catalog.Controls.AuthorizeViewGovernance is not null;

    internal async ValueTask<(string Gate, bool Set, bool Allows)> AskAsync(AgentOperatorRequest request, CancellationToken cancellationToken)
        => await AskAsGivenAsync(request switch
        {
            AgentOperatorRequest.Lift lift => lift with { Control = await StoredAsync(lift.ControlId, cancellationToken).ConfigureAwait(false) },
            AgentOperatorRequest.Release release => release with { Control = await StoredAsync(release.ControlId, cancellationToken).ConfigureAwait(false) },
            _ => request,
        }, cancellationToken).ConfigureAwait(false);

    // The gate sees a lift's or a release's Control as given, so pass only a control this request read from the store.
    internal async ValueTask<(string Gate, bool Set, bool Allows)> AskAsGivenAsync(AgentOperatorRequest request, CancellationToken cancellationToken)
    {
        var (gate, name) = _catalog.Controls.For(request);
        return (name, gate is not null, gate is not null && await gate(request, cancellationToken).ConfigureAwait(false));
    }

    private async ValueTask<AgentControl?> StoredAsync(Guid controlId, CancellationToken cancellationToken)
        => await _controls.GetControlAsync(controlId, cancellationToken).ConfigureAwait(false) is { } row ? AgentControl.Of(row) : null;

    internal async ValueTask<IReadOnlyList<Guid>> HoldSegmentsAsync(Guid controlId, int limit, CancellationToken cancellationToken)
        => [.. (await ((ISignalInboxStore)_store).FindControlHoldsAsync(controlId, _clock.GetUtcNow(), null, limit, cancellationToken).ConfigureAwait(false))
            .Select(hold => hold.WorkflowId)];

    /// <summary>Reads every active control.</summary>
    /// <param name="cancellationToken">Cancels the request.</param>
    /// <returns>The active controls, oldest first.</returns>
    /// <exception cref="UnauthorizedAccessException">The view gate denied the request, or is not set.</exception>
    public async ValueTask<IReadOnlyList<AgentControl>> ListControlsAsync(CancellationToken cancellationToken = default)
    {
        await _catalog.Controls.AuthorizeAsync(new AgentOperatorRequest.List(), cancellationToken).ConfigureAwait(false);
        var controls = await _controls.ReadControlsAsync(cancellationToken).ConfigureAwait(false);
        return [.. controls.Active.OrderBy(c => c.Epoch).Select(AgentControl.Of)];
    }

    /// <summary>
    /// Explains which active controls hold a run, and why, as its next node start would decide from the
    /// controls as they are now.
    /// </summary>
    /// <param name="runId">The run.</param>
    /// <param name="cancellationToken">Cancels the request.</param>
    /// <returns>The decision, or null when no agent run has this id.</returns>
    /// <exception cref="UnauthorizedAccessException">The view gate denied the request, or is not set.</exception>
    public async ValueTask<AgentControlDecision?> ExplainAsync(Guid runId, CancellationToken cancellationToken = default)
    {
        await _catalog.Controls.AuthorizeAsync(new AgentOperatorRequest.Explain(runId), cancellationToken).ConfigureAwait(false);
        if (await _store.GetWorkflowAsync(await RunSegments.CurrentAsync(_store, runId, cancellationToken).ConfigureAwait(false), cancellationToken)
                .ConfigureAwait(false) is not { } graph
            || AgentRuns.Root(graph) is not (_, var seed))
        {
            return null;
        }
        var live = graph.Members.FirstOrDefault(m => m.WireName == AgentSlot.WireName && !m.State.IsTerminal());
        var lineage = live is null
            ? null
            : await AgentSlotRunner.LineageAsync(
                _store, live.JobId, JsonSerializer.Deserialize(live.Payload.Span, AgentJson.Default.AgentSlot)!, live.State, cancellationToken).ConfigureAwait(false);
        return await DecideAsync(seed, live?.JobId, lineage, cancellationToken).ConfigureAwait(false);
    }

    internal async ValueTask<AgentControlDecision> ExplainAsync(AgentRunRead.Projected read, CancellationToken cancellationToken)
    {
        await _catalog.Controls.AuthorizeAsync(new AgentOperatorRequest.Explain(read.RunId), cancellationToken).ConfigureAwait(false);
        var current = read.Graph.Kept[^1];
        var live = current.Slots.FirstOrDefault(slot => !slot.Job.State.IsTerminal());
        var lineage = live is null ? null : AgentRuns.LineageOf(live.Job.JobId, live.Payload, live.Job.State, read.Graph.Slots);
        return await DecideAsync(current.Seed, live?.Job.JobId, lineage, cancellationToken).ConfigureAwait(false);
    }

    private async ValueTask<AgentControlDecision> DecideAsync(AgentSeed seed, Guid? live, SlotLineage? lineage, CancellationToken cancellationToken)
    {
        var controls = await _controls.ReadControlsAsync(cancellationToken).ConfigureAwait(false);
        var subject = await AgentSlotRunner.SubjectAsync(_store, seed, live, lineage, controls.Active, cancellationToken).ConfigureAwait(false);
        return AgentControlRules.Decide(ControlPoint.NodeStart, subject, controls.Active);
    }

    /// <summary>Counts the runs in <paramref name="scope"/> that have not ended, so a drain can tell when its scope is empty.</summary>
    /// <param name="scope">The scope.</param>
    /// <param name="cancellationToken">Cancels the request.</param>
    /// <returns>How many runs in the scope still run or wait.</returns>
    /// <exception cref="UnauthorizedAccessException">The view gate denied the request, or is not set.</exception>
    public async ValueTask<AgentDrainStatus> DrainStatusAsync(AgentControlScope scope, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(scope);
        await _catalog.Controls.AuthorizeAsync(new AgentOperatorRequest.DrainStatus(scope), cancellationToken).ConfigureAwait(false);
        var live = 0;
        if (scope.IndexRow is not { } index)
        {
            if (await _store.GetJobAsync(Guid.Parse(scope.Value), cancellationToken).ConfigureAwait(false) is { WorkflowId: { } segment })
            {
                var run = await RunSegments.RunOfAsync(_store, segment, cancellationToken).ConfigureAwait(false) ?? segment;
                if (await IsLiveAsync(await RunSegments.CurrentAsync(_store, run, cancellationToken).ConfigureAwait(false), cancellationToken).ConfigureAwait(false))
                {
                    live++;
                }
            }
            return new AgentDrainStatus(live);
        }
        var runs = (IRunIndexStore)_store;
        var liveRuns = new HashSet<Guid>();
        Guid? after = null;
        while (await runs.FindRunsAsync(index.Key, index.Value, after, PageSize, cancellationToken).ConfigureAwait(false) is { Count: > 0 } page)
        {
            foreach (var segment in page)
            {
                if (await IsLiveAsync(segment, cancellationToken).ConfigureAwait(false))
                {
                    liveRuns.Add(await RunSegments.RunOfAsync(_store, segment, cancellationToken).ConfigureAwait(false) ?? segment);
                }
            }
            after = page[^1];
        }
        return new AgentDrainStatus(liveRuns.Count);
    }

    /// <summary>
    /// Reads one page of the governance audit trail, oldest first. The <see cref="AgentControlGates.AuthorizeViewGovernance"/>
    /// gate decides what the read may see: every record, or only those of runs with some scope attributes, and
    /// the protected detail or not. Page on with <see cref="AgentGovernanceQuery.After"/> set to the last
    /// record's sequence.
    /// </summary>
    /// <param name="query">The filter and the page.</param>
    /// <param name="cancellationToken">Cancels the request.</param>
    /// <returns>
    /// Up to <see cref="AgentGovernanceQuery.Limit"/> records that match both the query and the gate's access;
    /// empty past the last. Each <see cref="GovernanceRecord.Detail"/> is null unless the access views sensitive data.
    /// </returns>
    /// <exception cref="UnauthorizedAccessException">The gate denied the request, or is not set.</exception>
    public async ValueTask<IReadOnlyList<GovernanceRecordRow>> ListGovernanceRecordsAsync(
        AgentGovernanceQuery query, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        return (await ReadGovernanceRecordsAsync(query, cancellationToken).ConfigureAwait(false)).Rows;
    }

    // The read of ListGovernanceRecordsAsync, with the access the gate gave it, so the dashboard can say why a detail is missing.
    internal async ValueTask<(IReadOnlyList<GovernanceRecordRow> Rows, GovernanceAccess Access)> ReadGovernanceRecordsAsync(
        AgentGovernanceQuery query, CancellationToken cancellationToken)
    {
        var gate = _catalog.Controls.AuthorizeViewGovernance;
        var access = gate is null ? null : await gate(query, cancellationToken).ConfigureAwait(false);
        if (access is null)
        {
            throw AgentControlGates.Denied(nameof(AgentControlGates.AuthorizeViewGovernance), gate is null);
        }
        var rows = await _audit.ListGovernanceRecordsAsync(
            new GovernanceRecordQuery
            {
                After = query.After,
                Limit = query.Limit,
                RunId = query.RunId,
                ExecutionId = query.ExecutionId,
                Kind = query.Kind,
                Attributes = [.. query.Attributes.Concat(access.Filter).Select(pair => new RunAttribute(pair.Key, pair.Value))],
            },
            cancellationToken).ConfigureAwait(false);
        return (access.ViewSensitiveData ? rows : [.. rows.Select(row => row with { Record = row.Record with { Detail = null } })], access);
    }

    /// <summary>
    /// Reads every governance audit exporter that a process has registered, with its cursor and lease. An
    /// exporter registers with its first batch, and the purge never deletes a record above its cursor.
    /// </summary>
    /// <param name="cancellationToken">Cancels the request.</param>
    /// <returns>The exporters, by id.</returns>
    /// <exception cref="UnauthorizedAccessException">The view gate denied the request, or is not set.</exception>
    public async ValueTask<IReadOnlyList<GovernanceExporterRow>> ListGovernanceExportersAsync(CancellationToken cancellationToken = default)
    {
        await _catalog.Controls.AuthorizeAsync(new AgentOperatorRequest.ListExporters(), cancellationToken).ConfigureAwait(false);
        return await _audit.ListGovernanceExportersAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Sets the terms of a budget: creates it, or changes its mode and limit and keeps what it consumed and
    /// reserved. A budget of a run is that run's own budget, and the run must exist. Every other scope is a
    /// budget the host's <see cref="GovernanceBuilder.Budget"/> sets, and a scope and unit that no budget it sets
    /// matches, as no run would draw on it, change nothing. A change also enqueues, in the same transaction, the
    /// pass that resumes every run the budget holds as <see cref="AgentWaitReason.BudgetExhausted"/>; each then
    /// tries its effect again, and holds again when the budget still has too little left. It then writes a
    /// <see cref="GovernanceRecordKind.BudgetEvent"/> record with reason code <c>budget-set</c>, once per
    /// <see cref="AgentBudgetRequest.ChangeId"/>.
    /// </summary>
    /// <param name="request">The budget's new terms.</param>
    /// <param name="cancellationToken">Cancels the request.</param>
    /// <returns>
    /// Whether the budget was created, changed, or already had these terms; <see cref="AgentBudgetSetResult.NotFound"/>
    /// for a run that does not exist; or <see cref="AgentBudgetSetResult.Undeclared"/> for a scope and unit the host
    /// sets no budget at. The last two write nothing, not even the record.
    /// </returns>
    /// <exception cref="UnauthorizedAccessException">The <see cref="AgentControlGates.AuthorizeBudget"/> gate denied the request, or is not set.</exception>
    /// <exception cref="ArgumentException">
    /// The scope is <see cref="AgentBudgetScope.EachValueOf"/>, which names no one budget, or the unit is not valid.
    /// </exception>
    /// <exception cref="InvalidOperationException">The budget counts another unit.</exception>
    public async ValueTask<AgentBudgetSetResult> SetBudgetAsync(AgentBudgetRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.Scope.Value is not { } value)
        {
            throw new ArgumentException("A budget change names one budget. EachValueOf names one per value; name the value with Attribute.", nameof(request));
        }
        GovernanceBuilder.RequireUnit(request.Unit);
        ArgumentOutOfRangeException.ThrowIfNegative(request.Limit);
        await _catalog.Controls.AuthorizeAsync(new AgentOperatorRequest.SetBudget(request), cancellationToken).ConfigureAwait(false);

        var key = BudgetRules.Key(request.Scope.Key, value, request.Unit);
        var run = request.Scope.Key == ReservedKeys.Run ? Guid.Parse(value) : (Guid?)null;
        if (run is null && !BudgetRules.IsDeclared(_catalog.Governance.Budgets, request.Scope, request.Unit))
        {
            return AgentBudgetSetResult.Undeclared;
        }
        var segment = run is { } runId ? await RunSegments.CurrentAsync(_store, runId, cancellationToken).ConfigureAwait(false) : (Guid?)null;
        var now = _clock.GetUtcNow();
        var set = await ((IBudgetStore)_store).SetBudgetAsync(
            new NewBudget { BudgetKey = key, Mode = request.Mode, Unit = request.Unit, Limit = request.Limit, WorkflowId = segment },
            AgentControlSweep.BudgetResume(BudgetRules.HoldId(key), Guid.NewGuid(), _catalog.Queue, now), now, cancellationToken: cancellationToken).ConfigureAwait(false);
        switch (set)
        {
            case BudgetSetResult.Conflict:
                throw new InvalidOperationException($"Budget {key} exists and counts another unit or belongs to another run.");
            case BudgetSetResult.NotFound:
                return AgentBudgetSetResult.NotFound;
        }
        await _audit.AppendGovernanceRecordsAsync([AgentGovernance.BudgetSet(request, key, run)], now, cancellationToken: cancellationToken).ConfigureAwait(false);
        return set switch
        {
            BudgetSetResult.Created => AgentBudgetSetResult.Created,
            BudgetSetResult.Changed => AgentBudgetSetResult.Changed,
            BudgetSetResult.Unchanged => AgentBudgetSetResult.Unchanged,
            _ => throw new InvalidOperationException($"Setting budget {key} returned {set}."),
        };
    }

    /// <summary>
    /// Removes a governance audit exporter and its cursor, so the purge no longer keeps the records it has not
    /// exported. Remove it from <c>UseAgents</c> in every process first: a process that still runs it registers
    /// it again with its next batch, and sends it every record that is left from the start. The sink must drop
    /// the records it already holds by <see cref="GovernanceRecord.RecordId"/>.
    /// </summary>
    /// <param name="exporterId">The exporter.</param>
    /// <param name="actor">Who removes it.</param>
    /// <param name="cancellationToken">Cancels the request.</param>
    /// <returns>True when it was registered; false when no exporter has this id.</returns>
    /// <exception cref="UnauthorizedAccessException">
    /// The <see cref="AgentControlGates.AuthorizeRemoveExporter"/> gate denied the request, or is not set.
    /// </exception>
    public async ValueTask<bool> RemoveGovernanceExporterAsync(string exporterId, string actor, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(exporterId);
        ArgumentException.ThrowIfNullOrEmpty(actor);
        await _catalog.Controls.AuthorizeAsync(new AgentOperatorRequest.RemoveExporter(exporterId, actor), cancellationToken).ConfigureAwait(false);
        return await _audit.RemoveGovernanceExporterAsync(exporterId, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// For an execution, the run it belongs to; and for a quarantine, the records it holds: those of a capability
    /// at capability scope, else those of the runs with the scope's index row, or with an execution's run. The run
    /// and the hold are null for an execution whose job is not a slot of an agent run.
    /// </summary>
    private async ValueTask<(Guid? RunId, GovernanceHoldScope? AuditHold)> AuditScopeOfAsync(AgentControlRequest request, CancellationToken cancellationToken)
    {
        var scope = request.Scope;
        var runId = scope is { Kind: ControlScopeKind.Level, Key: ControlLevels.Execution }
            ? await ExecutionRunOfAsync(request, cancellationToken).ConfigureAwait(false)
            : null;
        if (request.Verb != ControlVerb.Quarantine)
        {
            return (runId, null);
        }
        if (scope is { Kind: ControlScopeKind.Level, Key: ControlLevels.Capability })
        {
            return (runId, new GovernanceHoldScope.Capability(scope.Value));
        }
        var attribute = scope.IndexRow ?? (runId is { } run ? new RunAttribute(ReservedKeys.Run, run.ToString("D")) : null);
        return (runId, attribute is null ? null : new GovernanceHoldScope.Runs(attribute));
    }

    private async ValueTask<Guid?> ExecutionRunOfAsync(AgentControlRequest request, CancellationToken cancellationToken)
    {
        if (await _store.GetJobAsync(Guid.Parse(request.Scope.Value), cancellationToken).ConfigureAwait(false) is not { } job)
        {
            if (request.RunId is not { } listing)
            {
                throw new ArgumentException(
                    $"No job has execution {request.Scope.Value}. For an execution that a run lists before it creates the job, such as in "
                    + "AgentRun.Pending, set AgentControlRequest.RunId to that run.", nameof(request));
            }
            var indexed = await ((IRunIndexStore)_store).FindRunsAsync(ReservedKeys.Run, listing.ToString("D"), null, 1, cancellationToken).ConfigureAwait(false);
            return indexed.Count > 0
                ? listing
                : throw new ArgumentException($"No job has execution {request.Scope.Value}, and run {listing:D} does not exist.", nameof(request));
        }
        Guid? slotRun = job is { WireName: AgentSlot.WireName, WorkflowId: not null }
            ? JsonSerializer.Deserialize(AgentSlot.RawSeed(job.Payload), AgentJson.Default.AgentSeed)!.RunId
            : null;
        return request.RunId is not { } named || named == slotRun
            ? slotRun
            : throw new ArgumentException(
                $"Execution {request.Scope.Value} is {(slotRun is { } run ? $"a slot of run {run:D}" : "not a slot of an agent run")}, not of run {named:D}.",
                nameof(request));
    }

    /// <summary>
    /// For a control other than a drain on an execution, the child run the execution's slot starts or waits on,
    /// from the run's committed slots; null for any other control, or for a slot that does neither. A slot whose
    /// parent has not committed yet, such as the waiting slot or a held successor of a start slot that still
    /// runs, takes the child its parent starts. A run's first slot runs its start node and starts no child, so
    /// the agent's start node is never read, and the agent need not be registered in this host.
    /// </summary>
    private async ValueTask<Guid?> ChildOfAsync(AgentControlRequest request, CancellationToken cancellationToken)
    {
        if (request is not { Verb: not ControlVerb.Drain, Scope: { Kind: ControlScopeKind.Level, Key: ControlLevels.Execution } scope }
            || await SlotAsync(Guid.Parse(scope.Value), cancellationToken).ConfigureAwait(false) is not { } target)
        {
            return null;
        }
        var (work, lineage) = await WorkAndLineageAsync(target, cancellationToken).ConfigureAwait(false);
        if (ChildReports.StartedOrAwaited(work, lineage) is { } child)
        {
            return child;
        }
        return target.Slot is { Continues: null, Parent: { } parent }
               && await SlotAsync(parent, cancellationToken).ConfigureAwait(false) is { Job.State: not JobState.Succeeded } above
               && await WorkAndLineageAsync(above, cancellationToken).ConfigureAwait(false) is (SlotWork.StartChild, var starter)
            ? ChildReports.ChildRunId(starter.Original)
            : null;
    }

    private async ValueTask<(SlotWork Work, SlotLineage Lineage)> WorkAndLineageAsync(AgentSlotRecord target, CancellationToken cancellationToken)
        => (await WorkOfAsync(target.Job.JobId, target.Slot, target.Seed, target.WorkflowId, startNode: "", cancellationToken).ConfigureAwait(false),
            await AgentSlotRunner.LineageAsync(_store, target.Job.JobId, target.Slot, target.Job.State, cancellationToken).ConfigureAwait(false));

    /// <summary>Slot <paramref name="slotId"/> of an agent run other than its first, or null.</summary>
    private async ValueTask<AgentSlotRecord?> SlotAsync(Guid slotId, CancellationToken cancellationToken)
        => await _store.GetJobAsync(slotId, cancellationToken).ConfigureAwait(false) is { WireName: AgentSlot.WireName, WorkflowId: { } workflowId } job
           && JsonSerializer.Deserialize(job.Payload.Span, AgentJson.Default.AgentSlot) is { Parent: not null } slot
            ? new AgentSlotRecord(job, slot, JsonSerializer.Deserialize(AgentSlot.RawSeed(job.Payload), AgentJson.Default.AgentSeed)!, workflowId)
            : null;

    private sealed record AgentSlotRecord(JobRecord Job, AgentSlot Slot, AgentSeed Seed, Guid WorkflowId);

    /// <summary>What slot <paramref name="slotId"/> of <paramref name="seed"/>'s run does, from its parent's committed output.</summary>
    private async ValueTask<SlotWork> WorkOfAsync(
        Guid slotId, AgentSlot slot, AgentSeed seed, Guid workflowId, string startNode, CancellationToken cancellationToken)
    {
        SlotOutput? parentOutput = null;
        if (slot.Continues is { } continues)
        {
            parentOutput = await AgentSlotRunner.ReadOutputAtAsync((IStateBlobStore)_store, seed, workflowId, continues, cancellationToken).ConfigureAwait(false);
        }
        else if (slot.Parent is { } parent && await _store.GetJobAsync(parent, cancellationToken).ConfigureAwait(false) is { } parentJob)
        {
            parentOutput = await AgentSlotRunner.ReadOutputAsync(_store, parentJob, cancellationToken).ConfigureAwait(false);
        }
        var rerunOf = slot.Reruns is [.., var of] ? (await _store.GetJobAsync(of, cancellationToken).ConfigureAwait(false))?.State : null;
        return AgentRuns.Resolve(slotId, slot, seed, startNode, parentOutput, rerunOf);
    }

    private async ValueTask<bool> IsLiveAsync(Guid runId, CancellationToken cancellationToken)
        => await _store.GetWorkflowAsync(runId, cancellationToken).ConfigureAwait(false) is { } graph
           && graph.Members.Any(m => !m.State.IsTerminal());
}

/// <summary>
/// The gates of the <see cref="AgentOperator"/> calls and the <see cref="AgentMonitor"/> reads: one per verb, one
/// for the operator reads, and one for each kind of monitor read. Each receives the request, so an app can let a
/// tenant admin control only the runs of its own tenant. A gate that is not set denies every request.
/// </summary>
public sealed class AgentControlGates
{
    /// <summary>Decides whether a cancel control may be applied or lifted.</summary>
    public Func<AgentOperatorRequest, CancellationToken, ValueTask<bool>>? AuthorizeCancel { get; set; }

    /// <summary>Decides whether a quarantine control may be applied. It never allows a release.</summary>
    public Func<AgentOperatorRequest, CancellationToken, ValueTask<bool>>? AuthorizeQuarantine { get; set; }

    /// <summary>Decides whether a disable control may be applied or lifted.</summary>
    public Func<AgentOperatorRequest, CancellationToken, ValueTask<bool>>? AuthorizeDisable { get; set; }

    /// <summary>Decides whether a drain control may be applied or lifted.</summary>
    public Func<AgentOperatorRequest, CancellationToken, ValueTask<bool>>? AuthorizeDrain { get; set; }

    /// <summary>Decides whether a revoke control may be applied.</summary>
    public Func<AgentOperatorRequest, CancellationToken, ValueTask<bool>>? AuthorizeRevoke { get; set; }

    /// <summary>Decides whether a quarantine may be released, the only way a quarantine ends.</summary>
    public Func<AgentOperatorRequest, CancellationToken, ValueTask<bool>>? AuthorizeRelease { get; set; }

    /// <summary>Decides whether a budget may be created or changed. Raising a budget lets the runs it held spend again.</summary>
    public Func<AgentOperatorRequest, CancellationToken, ValueTask<bool>>? AuthorizeBudget { get; set; }

    /// <summary>Decides whether a node execution, or every in-flight execution of a run, may be rerun.</summary>
    public Func<AgentOperatorRequest, CancellationToken, ValueTask<bool>>? AuthorizeRerun { get; set; }

    /// <summary>
    /// Decides whether a governance audit exporter may be removed. A removal lets the purge delete records the
    /// exporter has not exported, so allow it only to an operator who may decide that.
    /// </summary>
    public Func<AgentOperatorRequest, CancellationToken, ValueTask<bool>>? AuthorizeRemoveExporter { get; set; }

    /// <summary>
    /// Decides whether the controls may be listed, a run explained, a scope's drain status read, or the audit
    /// exporters listed. A list request carries no scope and returns the controls of every scope, every tenant's
    /// included, so allow it only to an operator who may see them all.
    /// </summary>
    public Func<AgentOperatorRequest, CancellationToken, ValueTask<bool>>? AuthorizeView { get; set; }

    /// <summary>
    /// Decides whether <see cref="AgentMonitor"/> may list and count runs, or read an agent's definition, the budgets
    /// a run draws on, or the slots of a run with what each one decided. A list or a count asks with the filter it
    /// was given, so a gate that serves one tenant can allow only a filter that names that tenant's attribute. It
    /// never opens the states a slot received and committed;
    /// <see cref="AuthorizeViewRunState"/> decides those. A run's budgets include those of the runs above it and the
    /// budgets the host sets for the agent, an attribute, or every run, which count the spend of other runs too, so a
    /// gate that allows one tenant's runs also shows that tenant those totals.
    /// </summary>
    public Func<AgentOperatorRequest, CancellationToken, ValueTask<bool>>? AuthorizeViewRuns { get; set; }

    /// <summary>
    /// Decides whether <see cref="AgentMonitor"/> may read the states a slot received and committed. A state holds
    /// whatever the agent's nodes keep in it, which can be sensitive, so allow it only to an operator who may see
    /// that data.
    /// </summary>
    public Func<AgentOperatorRequest, CancellationToken, ValueTask<bool>>? AuthorizeViewRunState { get; set; }

    /// <summary>
    /// Decides what a read of the governance audit trail may see. Return <see cref="GovernanceAccess.Everything"/>,
    /// or <see cref="GovernanceAccess.Only"/> with a tenant's attributes so a tenant admin sees only the records of
    /// its tenant's runs, and set <see cref="GovernanceAccess.ViewSensitiveData"/> to show the protected detail.
    /// Return null to deny. Not set, it denies every read.
    /// </summary>
    public Func<AgentGovernanceQuery, CancellationToken, ValueTask<GovernanceAccess?>>? AuthorizeViewGovernance { get; set; }

    internal (Func<AgentOperatorRequest, CancellationToken, ValueTask<bool>>? Gate, string Name) For(AgentOperatorRequest request) => request switch
    {
        AgentOperatorRequest.Apply apply => ForVerb(apply.Control.Verb),
        AgentOperatorRequest.Lift { Control: { } control } => ForVerb(control.Verb),
        AgentOperatorRequest.Release => (AuthorizeRelease, nameof(AuthorizeRelease)),
        AgentOperatorRequest.Rerun or AgentOperatorRequest.RerunRun => (AuthorizeRerun, nameof(AuthorizeRerun)),
        AgentOperatorRequest.SetBudget => (AuthorizeBudget, nameof(AuthorizeBudget)),
        AgentOperatorRequest.RemoveExporter => (AuthorizeRemoveExporter, nameof(AuthorizeRemoveExporter)),
        AgentOperatorRequest.Lift or AgentOperatorRequest.List or AgentOperatorRequest.Explain or AgentOperatorRequest.DrainStatus
            or AgentOperatorRequest.ListExporters => (AuthorizeView, nameof(AuthorizeView)),
        AgentOperatorRequest.ListRuns or AgentOperatorRequest.ViewDefinition or AgentOperatorRequest.ViewBudgets
            or AgentOperatorRequest.ViewSlots => (AuthorizeViewRuns, nameof(AuthorizeViewRuns)),
        AgentOperatorRequest.ViewSlotStates => (AuthorizeViewRunState, nameof(AuthorizeViewRunState)),
        _ => throw new UnreachableException($"No gate decides a {request.GetType().Name} request."),
    };

    internal async ValueTask AuthorizeAsync(AgentOperatorRequest request, CancellationToken cancellationToken)
    {
        var (gate, name) = For(request);
        if (gate is null || !await gate(request, cancellationToken).ConfigureAwait(false))
        {
            throw Denied(name, gate is null);
        }
    }

    internal static UnauthorizedAccessException Denied(string name, bool unset)
        => new($"The {name} gate {(unset ? "is not set, so it denies every request" : "denied this request")}. " +
               $"Set AgentsBuilder.Controls.{name} in UseAgents to allow it.");

    private (Func<AgentOperatorRequest, CancellationToken, ValueTask<bool>>? Gate, string Name) ForVerb(ControlVerb verb) => verb switch
    {
        ControlVerb.Cancel => (AuthorizeCancel, nameof(AuthorizeCancel)),
        ControlVerb.Quarantine => (AuthorizeQuarantine, nameof(AuthorizeQuarantine)),
        ControlVerb.Disable => (AuthorizeDisable, nameof(AuthorizeDisable)),
        ControlVerb.Drain => (AuthorizeDrain, nameof(AuthorizeDrain)),
        ControlVerb.Revoke => (AuthorizeRevoke, nameof(AuthorizeRevoke)),
        _ => (AuthorizeView, nameof(AuthorizeView)),
    };
}

/// <summary>
/// An <see cref="AgentOperator"/> call or an <see cref="AgentMonitor"/> read, as its gate sees it. Pass one to
/// <see cref="AgentOperator.CanAsync"/> to ask whether its gate allows it.
/// </summary>
public abstract record AgentOperatorRequest
{
    private AgentOperatorRequest()
    {
    }

    /// <summary>An apply of <paramref name="Control"/>.</summary>
    public sealed record Apply(AgentControlRequest Control) : AgentOperatorRequest;

    /// <summary>A lift of <paramref name="ControlId"/> by <paramref name="Actor"/>. <paramref name="Control"/> is null when no control has the id.</summary>
    public sealed record Lift(Guid ControlId, AgentControl? Control, string Actor) : AgentOperatorRequest;

    /// <summary>A release of quarantine <paramref name="ControlId"/> by <paramref name="Actor"/>. <paramref name="Control"/> is null when no control has the id.</summary>
    public sealed record Release(Guid ControlId, AgentControl? Control, string Actor) : AgentOperatorRequest;

    /// <summary>A rerun of execution <paramref name="ExecutionId"/> by <paramref name="Actor"/>, for <paramref name="Reason"/>.</summary>
    public sealed record Rerun(Guid ExecutionId, string Actor, string Reason) : AgentOperatorRequest;

    /// <summary>A rerun of every in-flight execution of run <paramref name="RunId"/> by <paramref name="Actor"/>, for <paramref name="Reason"/>.</summary>
    public sealed record RerunRun(Guid RunId, string Actor, string Reason) : AgentOperatorRequest;

    /// <summary>A read of the active controls.</summary>
    public sealed record List : AgentOperatorRequest;

    /// <summary>A change of a budget to <paramref name="Budget"/>.</summary>
    public sealed record SetBudget(AgentBudgetRequest Budget) : AgentOperatorRequest;

    /// <summary>An explanation of the controls that hold <paramref name="RunId"/>.</summary>
    public sealed record Explain(Guid RunId) : AgentOperatorRequest;

    /// <summary>A read of how many runs in <paramref name="Scope"/> have not ended.</summary>
    public sealed record DrainStatus(AgentControlScope Scope) : AgentOperatorRequest;

    /// <summary>A read of the governance audit exporters.</summary>
    public sealed record ListExporters : AgentOperatorRequest;

    /// <summary>A removal of governance audit exporter <paramref name="ExporterId"/> by <paramref name="Actor"/>.</summary>
    public sealed record RemoveExporter(string ExporterId, string Actor) : AgentOperatorRequest;

    /// <summary>
    /// A list or a count of the runs that match <paramref name="Filter"/>, through <see cref="AgentMonitor.ListRunsAsync"/>,
    /// <see cref="AgentMonitor.CountRunsAsync"/>, or <see cref="AgentMonitor.CountRunsByStatusAsync"/>.
    /// </summary>
    /// <param name="Filter">The filter the read was given.</param>
    public sealed record ListRuns(AgentRunFilter Filter) : AgentOperatorRequest;

    /// <summary>A read of the definition of agent <paramref name="Agent"/> through <see cref="AgentMonitor.GetDefinitionAsync"/>.</summary>
    /// <param name="Agent">The agent's name.</param>
    public sealed record ViewDefinition(string Agent) : AgentOperatorRequest;

    /// <summary>A read of the budgets run <paramref name="RunId"/> draws on, through <see cref="AgentMonitor.GetRunBudgetsAsync"/>.</summary>
    /// <param name="RunId">The run.</param>
    public sealed record ViewBudgets(Guid RunId) : AgentOperatorRequest;

    /// <summary>A read of the slots of run <paramref name="RunId"/>, through <see cref="AgentMonitor.ListSlotsAsync"/>.</summary>
    /// <param name="RunId">The run.</param>
    public sealed record ViewSlots(Guid RunId) : AgentOperatorRequest;

    /// <summary>
    /// A read of the states that slot <paramref name="ExecutionId"/> of run <paramref name="RunId"/> received and
    /// committed, through <see cref="AgentMonitor.GetSlotStatesAsync"/>.
    /// </summary>
    /// <param name="RunId">The run.</param>
    /// <param name="ExecutionId">The slot.</param>
    public sealed record ViewSlotStates(Guid RunId, Guid ExecutionId) : AgentOperatorRequest;
}

/// <summary>How many runs of a scope have not ended.</summary>
/// <param name="LiveRuns">The runs that still run or wait.</param>
public sealed record AgentDrainStatus(int LiveRuns)
{
    /// <summary>True when every run of the scope has ended.</summary>
    public bool Empty => LiveRuns == 0;
}

/// <summary>Gets the <see cref="AgentOperator"/> of an operator.</summary>
public static class AgentOperatorExtensions
{
    /// <summary>The agent controls over this operator's store and clock, with the gates <c>UseAgents</c> set.</summary>
    /// <param name="operator">The operator.</param>
    /// <param name="services">The service provider that <c>UseAgents</c> registered into.</param>
    /// <returns>The agent operator.</returns>
    /// <exception cref="InvalidOperationException">
    /// The operator's store lacks a capability BackWave Agents needs: state blobs, the run index, the signal
    /// inbox, or agent controls.
    /// </exception>
    public static AgentOperator Agents(this BackWaveOperator @operator, IServiceProvider services)
        => new(@operator.Store, @operator.Clock, services.GetRequiredService<AgentCatalog>());
}
