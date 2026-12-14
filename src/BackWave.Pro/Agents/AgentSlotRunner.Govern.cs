using BackWave.Jobs;
using BackWave.Storage;

namespace BackWave.Pro.Agents;

/// <summary>
/// What a governed slot works with: its attempt, its run, and its stores. <paramref name="DrainsAfter"/> is true
/// when an active drain names this slot, so a wait it holds hands the run on at once.
/// </summary>
internal sealed record GovernedSlot(
    IServiceProvider Services, RegisteredAgent Agent, IJobStore Store, IStateBlobStore Blobs, AgentSeed Seed, byte[] RawSeed, JobTags Tags,
    Guid WorkflowId, AgentSlot Slot, SlotOutput? ParentOutput, JobContext Context, TimeProvider Clock, bool DrainsAfter);

internal sealed partial class AgentSlotRunner
{
    /// <summary>
    /// How many decisions an attempt makes before a moved control epoch retries the attempt instead. An
    /// approval that another action used adds one decision, and no more.
    /// </summary>
    private const int MaxDecisions = 3;

    /// <summary>
    /// Decides and dispatches the governed effect a node proposed, in this order. An earlier Allow of the same
    /// action that recorded no outcome gets an OutcomeUnknown record. A slot that waits for an approval takes
    /// the answer that a slot of the action took before and no decision turned away, or asks the signal inbox:
    /// it takes the answer, times out, or holds until the answer or the deadline. The proposal is parsed and
    /// evaluated, with the answer and its approver,
    /// and the decision is recorded only while this attempt is live, the controls it read are current, and no
    /// other action used its approval; when the controls moved, it reads them again and decides again, and
    /// when the approval was used, it decides again without it. An allowed effect is dispatched with the
    /// action's idempotency key, its Outcome record is written even when the attempt is cancelled by then, its
    /// result is stored, and the output names the result. A denied effect is Unknown when an earlier attempt
    /// was allowed to dispatch it. A held effect pauses the run, so the lift runs this step again. An effect
    /// that requires an approval hands the wait to its successor, with the deadline counted from the first
    /// decision that asked; when it turned an answer away, the decision names it and the wait goes on to the
    /// same deadline. Every case but the hold appends the due-now successor.
    /// </summary>
    private async ValueTask GovernAsync(
        GovernedSlot slot, SlotWork.Govern govern, ControlSet controls, ControlSubject subject, CancellationToken cancellationToken)
    {
        var (store, seed, context, clock) = (slot.Store, slot.Seed, slot.Context, slot.Clock);
        var audit = (IGovernanceAuditStore)store;
        var records = await ActionRecordsAsync(audit, govern.ActionId, cancellationToken).ConfigureAwait(false);
        var mayHaveHappened = await CloseEarlierDispatchesAsync(store, records, context, clock, cancellationToken).ConfigureAwait(false);

        var registration = catalog.Governance.Find(govern.Effect);
        var parse = registration?.Parse(govern.Parameters, slot.Agent)
            ?? new EffectParse.Invalid("unknown-effect", $"No effect named '{govern.Effect}' is registered with UseGovernance.");
        var parsed = parse as EffectParse.Parsed;
        var actionHash = parsed is null ? null : EffectRules.ActionHash(govern.ActionId, govern.Effect, parsed.Parameters);

        ApprovalEvidence approval = new ApprovalEvidence.None();
        if (govern.Approval is { } wait)
        {
            if (await AnswerOfAsync(slot, govern, wait, Approvals.TurnedAway(records), cancellationToken).ConfigureAwait(false) is not { } answer)
            {
                return;
            }
            approval = answer;
        }

        PolicyVerdict verdict;
        GovernanceRecord decision;
        DateTimeOffset decidedAt;
        for (var round = 1; ; round++)
        {
            var now = clock.GetUtcNow();
            var approver = (approval as ApprovalEvidence.Approved)?.Approver;
            var request = parsed is null
                ? null
                : registration!.Typed(Request(seed, context, govern, registration, parsed, now) with { Approver = approver }, parsed.Effect);
            var atDispatch = AgentControlRules.Decide(ControlPoint.Dispatch, subject, controls.Active);
            var external = request is null ? ExternalResult.NotConfigured
                : EffectRules.ControlDenials(atDispatch, registration!.Requires).Count > 0 ? new ExternalResult.NotAsked()
                : await AskEngineAsync(slot.Services, request, cancellationToken).ConfigureAwait(false);
            verdict = EffectRules.Evaluate(new EffectEvaluation(
                govern.Effect,
                atDispatch,
                AgentControlRules.HoldOf(ControlPoint.Dispatch, subject, controls.Active),
                parse is EffectParse.Invalid invalid ? new EffectProblem(invalid.Code, invalid.Reason) : null,
                registration?.Requires ?? [],
                seed.Capabilities,
                request is null ? [] : registration!.Policies(request, parsed!.Effect),
                request is null ? [] : [.. catalog.Governance.Constraints.Select(c => new NamedCheck(c.Name, () => c.Check(request)))],
                external,
                actionHash,
                approval));
            decision = AgentGovernance.EffectDecision(
                seed, slot.WorkflowId, context.JobId, context.Attempt, govern.ActionId, govern.Effect, actionHash, controls.Epoch, verdict,
                store.Bounds.MaxGovernanceDetailBytes);
            decidedAt = clock.GetUtcNow();
            var written = await audit.RecordDecisionAsync(decision, decidedAt, cancellationToken: cancellationToken).ConfigureAwait(false);
            if (written == GovernanceWriteResult.Recorded)
            {
                break;
            }
            if (written == GovernanceWriteResult.AlreadyRecorded)
            {
                var recorded = (await audit.ListGovernanceRecordsAsync(new GovernanceRecordQuery { RecordId = decision.RecordId, Limit = 1 }, cancellationToken)
                    .ConfigureAwait(false)).Single();
                (decision, decidedAt) = (recorded.Record, recorded.RecordedAt);
                verdict = AgentGovernance.VerdictOf(decision);
                break;
            }
            if (written == GovernanceWriteResult.AttemptNotLive)
            {
                throw new InvalidOperationException(
                    $"Agent run {seed.RunId}: governed slot {context.JobId} attempt {context.Attempt} is not live, so it dispatches nothing.");
            }
            if (written == GovernanceWriteResult.ApprovalUsed)
            {
                approval = new ApprovalEvidence.Used(verdict.ApprovalId!.Value);
                continue;
            }
            if (round >= MaxDecisions)
            {
                throw new InvalidOperationException(
                    $"Agent run {seed.RunId}: the controls moved under {MaxDecisions} or more decisions of governed slot {context.JobId}; the attempt is retried.");
            }
            controls = await AgentControlSnapshot.For((IAgentControlStore)store).ReadAsync(clock, fresh: true, cancellationToken).ConfigureAwait(false);
        }

        SlotOutput output;
        switch (verdict.Decision)
        {
            case GovernanceDecision.Held:
                var held = await ((ISignalInboxStore)store).HoldAsync(
                    new ControlHoldRequest
                    {
                        WorkflowId = slot.WorkflowId,
                        SlotId = context.JobId,
                        Attempt = context.Attempt,
                        Successor = AgentRuns.Successor(context.JobId, slot.RawSeed, catalog.Queue, slot.Tags, DateTimeOffset.MaxValue),
                        Reason = HoldReason.Paused,
                        ControlId = verdict.HoldControl!.Value,
                    },
                    clock.GetUtcNow(), cancellationToken: cancellationToken).ConfigureAwait(false);
                if (!await HeldAsync(store, seed, slot.Slot, slot.ParentOutput, context, held, clock, cancellationToken).ConfigureAwait(false))
                {
                    throw new InvalidOperationException($"Agent run {seed.RunId}: holding governed slot {context.JobId} returned {held.GetType().Name}.");
                }
                return;
            case GovernanceDecision.Allow:
                var result = await registration!.DispatchAsync(
                    slot.Services, parsed!.Effect, new EffectContext(seed.RunId, context.JobId, govern.ActionId, context.Attempt), slot.Agent,
                    cancellationToken).ConfigureAwait(false);
                await audit.AppendGovernanceRecordsAsync([AgentGovernance.Outcome(decision)], clock.GetUtcNow(), cancellationToken: CancellationToken.None)
                    .ConfigureAwait(false);
                var address = await PutStateAsync(slot.Blobs, seed, slot.WorkflowId, result, cancellationToken).ConfigureAwait(false);
                output = new SlotOutput.Governed(govern.Effect, govern.ActionId, EffectVerdict.Succeeded, null, address, govern.Then);
                break;
            case GovernanceDecision.RequireApproval:
                output = new SlotOutput.AwaitingApproval(
                    govern.Effect, govern.ActionId, parsed!.Parameters, registration!.Requires, actionHash!,
                    govern.Approval?.Deadline ?? decidedAt + catalog.Governance.ApprovalTimeout, govern.Then);
                break;
            default:
                output = mayHaveHappened
                    ? new SlotOutput.Governed(
                        govern.Effect, govern.ActionId, EffectVerdict.Unknown,
                        $"An earlier attempt was allowed to dispatch the effect, so it may have happened. It was then denied: {verdict.Reason}",
                        null, govern.Then)
                    : new SlotOutput.Governed(govern.Effect, govern.ActionId, EffectVerdict.Denied, verdict.Reason, null, govern.Then);
                break;
        }
        context.SetOutput(output, AgentJson.Default.SlotOutput);
        var appendedAt = clock.GetUtcNow();
        await AppendAsync(
            store, seed, slot.WorkflowId, context, [AgentRuns.Successor(context.JobId, slot.RawSeed, catalog.Queue, slot.Tags, appendedAt)], appendedAt,
            cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// The answer to the approval <paramref name="wait"/> names: the one a slot of the action took before and
    /// that is not in <paramref name="turnedAway"/>, else
    /// the one this slot takes from the inbox, or Expired at the deadline. Null when the slot is done instead:
    /// it holds, for a control or until the answer or the deadline, or the run ended. A drain that names this
    /// slot makes its wait's successor due at once, so the run ends Drained there.
    /// </summary>
    private async ValueTask<ApprovalEvidence?> AnswerOfAsync(
        GovernedSlot slot, SlotWork.Govern govern, ApprovalWait wait, IReadOnlySet<Guid> turnedAway, CancellationToken cancellationToken)
    {
        var (store, context, clock) = (slot.Store, slot.Context, slot.Clock);
        var inbox = (ISignalInboxStore)store;
        var taken = Approvals.Taken(await inbox.ListSignalsAsync(slot.WorkflowId, cancellationToken).ConfigureAwait(false), wait.ActionHash, turnedAway);
        if (taken is not ApprovalEvidence.None)
        {
            return taken;
        }
        var decidedAt = clock.GetUtcNow();
        var decided = await inbox.DecideAsync(
            new WaitRequest
            {
                WorkflowId = slot.WorkflowId,
                SlotId = context.JobId,
                WaitKey = Approvals.WaitKey(wait.ActionHash),
                Successor = AgentRuns.Successor(context.JobId, slot.RawSeed, catalog.Queue, slot.Tags, slot.DrainsAfter ? decidedAt : wait.Deadline),
                Deadline = wait.Deadline,
            },
            decidedAt, cancellationToken).ConfigureAwait(false);
        if (await HeldAsync(store, slot.Seed, slot.Slot, slot.ParentOutput, context, decided, clock, cancellationToken).ConfigureAwait(false))
        {
            return null;
        }
        switch (decided)
        {
            case WaitDecision.Claimed claimed:
                return Approvals.Of(claimed.Signal, wait.ActionHash);
            case WaitDecision.TimedOut:
                return new ApprovalEvidence.Expired();
            default:
                context.SetOutput<SlotOutput>(
                    new SlotOutput.AwaitingApproval(
                        govern.Effect, govern.ActionId, govern.Parameters, wait.Required, wait.ActionHash, wait.Deadline, govern.Then),
                    AgentJson.Default.SlotOutput);
                return null;
        }
    }

    /// <summary>Reads every record of <paramref name="action"/>, in sequence order.</summary>
    private static async ValueTask<IReadOnlyList<GovernanceRecord>> ActionRecordsAsync(
        IGovernanceAuditStore audit, Guid action, CancellationToken cancellationToken)
    {
        var records = new List<GovernanceRecord>();
        var after = 0L;
        while (await audit.ListGovernanceRecordsAsync(new GovernanceRecordQuery { ActionId = action, After = after }, cancellationToken)
                   .ConfigureAwait(false) is { Count: > 0 } page)
        {
            records.AddRange(page.Select(row => row.Record));
            after = page[^1].Sequence;
        }
        return records;
    }

    /// <summary>
    /// Records OutcomeUnknown for each earlier Allow in <paramref name="records"/>, every record of the action,
    /// that has no outcome, in this execution or one this slot continues after a hold. The records are written
    /// only when this attempt is still live after the read: an attempt that is not live never is again, so an
    /// attempt live after the read read no Allow of a later attempt, and a zombie that did writes nothing. True
    /// when the effect may have happened: an earlier attempt was allowed to dispatch it.
    /// </summary>
    private static async ValueTask<bool> CloseEarlierDispatchesAsync(
        IJobStore store, IReadOnlyList<GovernanceRecord> records, JobContext context, TimeProvider clock, CancellationToken cancellationToken)
    {
        var audit = (IGovernanceAuditStore)store;
        var earlier = AgentGovernance.EarlierDispatches(records, context.JobId, context.Attempt);
        if (earlier.Unknown.Count > 0
            && EffectRules.IsLive(await store.GetJobAsync(context.JobId, cancellationToken).ConfigureAwait(false), context.Attempt, clock.GetUtcNow()))
        {
            await audit.AppendGovernanceRecordsAsync(earlier.Unknown, clock.GetUtcNow(), cancellationToken: cancellationToken).ConfigureAwait(false);
        }
        return earlier.MayHaveHappened;
    }

    private static EffectRequest Request(
        AgentSeed seed, JobContext context, SlotWork.Govern govern, EffectRegistration registration, EffectParse.Parsed parsed, DateTimeOffset now) => new()
    {
        RunId = seed.RunId,
        ExecutionId = context.JobId,
        ActionId = govern.ActionId,
        Attempt = context.Attempt,
        Definition = seed.Definition,
        DefinitionVersion = seed.Version,
        Deployment = seed.Deployment,
        Agent = seed.Agent,
        Principal = seed.Principal,
        Subject = seed.Subject,
        Attributes = ScopeAttributes.FromSeed(seed.Attributes),
        EffectName = registration.Name,
        RequiredCapabilities = registration.Requires,
        Parameters = parsed.Parameters,
        Now = now,
    };

    /// <summary>
    /// What the external engine says about <paramref name="request"/>. The engine's token is signaled at its
    /// timeout, and the wait ends at the timeout even when the engine ignores its token. A throw, a timeout,
    /// and an engine missing from DI are failures, which deny.
    /// </summary>
    private async ValueTask<ExternalResult> AskEngineAsync(IServiceProvider services, EffectRequest request, CancellationToken cancellationToken)
    {
        if (catalog.Governance.Engine is not { } engine)
        {
            return ExternalResult.NotConfigured;
        }
        if (engine.Resolve(services) is not { } instance)
        {
            return new ExternalResult.Failed("is not registered in DI");
        }
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(engine.Timeout);
        try
        {
            var decision = await instance.EvaluateAsync(request, timeout.Token).AsTask().WaitAsync(engine.Timeout, cancellationToken).ConfigureAwait(false);
            return decision is null ? new ExternalResult.Failed("returned no decision") : new ExternalResult.Decided(decision);
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            return exception is TimeoutException or OperationCanceledException
                ? new ExternalResult.Failed($"timed out after {engine.Timeout.TotalMilliseconds:0} ms")
                : new ExternalResult.Failed($"threw {exception.GetType().Name}");
        }
    }
}
