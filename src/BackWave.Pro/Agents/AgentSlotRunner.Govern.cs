using BackWave.Jobs;
using BackWave.Storage;

namespace BackWave.Pro.Agents;

/// <summary>What a governed slot works with: its attempt, its run, and its stores.</summary>
internal sealed record GovernedSlot(
    IServiceProvider Services, RegisteredAgent Agent, IJobStore Store, IStateBlobStore Blobs, AgentSeed Seed, byte[] RawSeed, JobTags Tags,
    Guid WorkflowId, AgentSlot Slot, SlotOutput? ParentOutput, JobContext Context, TimeProvider Clock);

internal sealed partial class AgentSlotRunner
{
    /// <summary>How many times a governed slot decides again after the control epoch moved under its decision.</summary>
    private const int MaxDecisions = 3;

    /// <summary>
    /// Decides and dispatches the governed effect a node proposed, in this order. An earlier Allow of the same
    /// action that recorded no outcome gets an OutcomeUnknown record. The proposal is parsed and evaluated,
    /// and the decision is recorded only while this attempt is live and the controls it read are current;
    /// when they moved, it reads them again and decides again. An allowed effect is dispatched with the
    /// action's idempotency key, its Outcome record is written even when the attempt is cancelled by then, its
    /// result is stored, and the output names the result. A denied effect is Unknown when an earlier attempt
    /// was allowed to dispatch it. A held effect pauses the run, so the lift runs this step again. Every case
    /// but the hold appends the successor that runs the node after the effect.
    /// </summary>
    private async ValueTask GovernAsync(
        GovernedSlot slot, SlotWork.Govern govern, ControlSet controls, ControlSubject subject, CancellationToken cancellationToken)
    {
        var (store, seed, context, clock) = (slot.Store, slot.Seed, slot.Context, slot.Clock);
        var audit = (IGovernanceAuditStore)store;
        var mayHaveHappened = await CloseEarlierDispatchesAsync(store, govern.ActionId, context, clock, cancellationToken).ConfigureAwait(false);

        var registration = catalog.Governance.Find(govern.Effect);
        var parse = registration?.Parse(govern.Parameters, slot.Agent)
            ?? new EffectParse.Invalid("unknown-effect", $"No effect named '{govern.Effect}' is registered with UseGovernance.");
        var parsed = parse as EffectParse.Parsed;

        PolicyVerdict verdict;
        GovernanceRecord decision;
        for (var round = 1; ; round++)
        {
            var now = clock.GetUtcNow();
            var request = parsed is null ? null : registration!.Typed(Request(seed, context, govern, registration, parsed, now), parsed.Effect);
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
                parsed?.ActionHash,
                new ApprovalEvidence.None()));
            decision = AgentGovernance.EffectDecision(
                seed, slot.WorkflowId, context.JobId, context.Attempt, govern.ActionId, govern.Effect, parsed?.ActionHash, controls.Epoch, verdict,
                store.Bounds.MaxGovernanceDetailBytes);
            var written = await audit.RecordDecisionAsync(decision, clock.GetUtcNow(), cancellationToken: cancellationToken).ConfigureAwait(false);
            if (written == GovernanceWriteResult.Recorded)
            {
                break;
            }
            if (written == GovernanceWriteResult.AlreadyRecorded)
            {
                decision = (await audit.ListGovernanceRecordsAsync(new GovernanceRecordQuery { RecordId = decision.RecordId, Limit = 1 }, cancellationToken)
                    .ConfigureAwait(false)).Single().Record;
                verdict = AgentGovernance.VerdictOf(decision);
                break;
            }
            if (written == GovernanceWriteResult.AttemptNotLive)
            {
                throw new InvalidOperationException(
                    $"Agent run {seed.RunId}: governed slot {context.JobId} attempt {context.Attempt} is not live, so it dispatches nothing.");
            }
            if (round == MaxDecisions)
            {
                throw new InvalidOperationException(
                    $"Agent run {seed.RunId}: the controls moved under each of {MaxDecisions} decisions of governed slot {context.JobId}; the attempt is retried.");
            }
            controls = await AgentControlSnapshot.For((IAgentControlStore)store).ReadAsync(clock, fresh: true, cancellationToken).ConfigureAwait(false);
        }

        SlotOutput.Governed output;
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
            default:
                output = mayHaveHappened
                    ? new SlotOutput.Governed(
                        govern.Effect, govern.ActionId, EffectVerdict.Unknown,
                        $"An earlier attempt was allowed to dispatch the effect, so it may have happened. It was then denied: {verdict.Reason}",
                        null, govern.Then)
                    : new SlotOutput.Governed(govern.Effect, govern.ActionId, EffectVerdict.Denied, verdict.Reason, null, govern.Then);
                break;
        }
        context.SetOutput<SlotOutput>(output, AgentJson.Default.SlotOutput);
        var appendedAt = clock.GetUtcNow();
        await AppendAsync(
            store, seed, slot.WorkflowId, context, [AgentRuns.Successor(context.JobId, slot.RawSeed, catalog.Queue, slot.Tags, appendedAt)], appendedAt,
            cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Reads every record of <paramref name="action"/> and records OutcomeUnknown for each earlier Allow of it
    /// that has no outcome, in this execution or one this slot continues after a hold. The records are written
    /// only when this attempt is still live after the read: an attempt that is not live never is again, so an
    /// attempt live after the read read no Allow of a later attempt, and a zombie that did writes nothing. True
    /// when the effect may have happened: an earlier attempt was allowed to dispatch it.
    /// </summary>
    private static async ValueTask<bool> CloseEarlierDispatchesAsync(
        IJobStore store, Guid action, JobContext context, TimeProvider clock, CancellationToken cancellationToken)
    {
        var audit = (IGovernanceAuditStore)store;
        var records = new List<GovernanceRecord>();
        var after = 0L;
        while (await audit.ListGovernanceRecordsAsync(new GovernanceRecordQuery { ActionId = action, After = after }, cancellationToken)
                   .ConfigureAwait(false) is { Count: > 0 } page)
        {
            records.AddRange(page.Select(row => row.Record));
            after = page[^1].Sequence;
        }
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
