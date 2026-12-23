using BackWave.Jobs;
using BackWave.Storage;

namespace BackWave.Pro.Agents;

/// <summary>
/// What a governed slot works with: its attempt, its run, and its stores. <paramref name="DrainsAfter"/> is true
/// when an active drain names this slot, so a wait it holds hands the run on at once.
/// </summary>
internal sealed record GovernedSlot(
    IServiceProvider Services, RegisteredAgent Agent, IJobStore Store, IStateBlobStore Blobs, AgentSeed Seed, byte[] RawSeed, JobTags Tags,
    Guid WorkflowId, AgentSlot Slot, SlotOutput? ParentOutput, JobContext Context, TimeProvider Clock, bool DrainsAfter, int Nodes);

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
    /// evaluated, with the answer and its approver and with a denial while a rerun of the proposing execution
    /// is requested, and the decision is recorded only while this attempt is
    /// live, the controls it read are current, and no other action used its approval; when the controls moved,
    /// it reads them again and decides again, and when the approval was used, it decides again without it. An allowed effect is dispatched with the
    /// action's idempotency key, its Outcome record is written even when the attempt is cancelled by then, its
    /// result is stored, and the output names the result. A denied effect is Unknown when an earlier attempt
    /// was allowed to dispatch it. A held effect pauses the run, so the lift runs this step again. An effect
    /// that requires an approval hands the wait to its successor, with the deadline counted from the first
    /// decision that asked; when it turned an answer away, the decision names it and the wait goes on to the
    /// same deadline. An Allow or a Deny after a wait ends it for good, so once the successor is appended, the
    /// answers to the approval that no slot took expire. Every case but the hold appends the due-now successor.
    /// <para>
    /// An allowed effect that spends reserves its bound on every budget the run draws on, in the transaction that
    /// records the Allow, so a retry reserves again for its own attempt and a dead attempt's reservation is
    /// charged at its bound by the sweep; an attempt cancelled, or failing to create the effect's handler, before
    /// the dispatch releases it. A Hard budget denies an effect with no bound. A spending effect whose bound
    /// selector throws or reads a negative value is denied before any policy or approval is asked. A budget with
    /// too little left records Held and holds the run until the budget changes. After the dispatch, the
    /// reservation settles at what the dispatch reported, before the Outcome record; a settle that frees budget,
    /// or a release that frees a Hard budget, resumes the runs that budget holds.
    /// </para>
    /// </summary>
    private async ValueTask GovernAsync(
        GovernedSlot slot, SlotWork.Govern govern, ControlSet controls, ControlSubject subject, CancellationToken cancellationToken)
    {
        var (store, seed, context, clock) = (slot.Store, slot.Seed, slot.Context, slot.Clock);
        var audit = (IGovernanceAuditStore)store;
        var budgets = (IBudgetStore)store;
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

        var spend = parsed is null ? null : registration!.Spend;
        var (bound, unreadableBound) = spend?.BoundOf(parsed!.Effect) ?? default;
        var problem = parse is EffectParse.Invalid invalid ? new EffectProblem(invalid.Code, invalid.Reason)
            : unreadableBound is not null ? BudgetRules.BoundUnreadable(govern.Effect, unreadableBound)
            : null;
        var lines = spend is null ? [] : BudgetRules.Lines(seed, slot.WorkflowId, spend.Unit, slot.Agent.RunBudgets, catalog.Governance.Budgets, Ancestors(seed));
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
            var rerunRequested = await store.GetJobAsync(LineageIds.Rerun(govern.ActionId), cancellationToken).ConfigureAwait(false) is not null;
            var external = request is null || problem is not null ? ExternalResult.NotConfigured
                : rerunRequested || EffectRules.ControlDenials(atDispatch, registration!.Requires).Count > 0 ? new ExternalResult.NotAsked()
                : await AskEngineAsync(slot.Services, request, cancellationToken).ConfigureAwait(false);
            verdict = EffectRules.Evaluate(new EffectEvaluation(
                govern.Effect,
                atDispatch,
                AgentControlRules.HoldOf(ControlPoint.Dispatch, subject, controls.Active),
                problem,
                registration?.Requires ?? [],
                Delegation.Grants(subject, controls.Active),
                request is null ? [] : registration!.Policies(request, parsed!.Effect),
                request is null ? [] : [.. catalog.Governance.Constraints.Select(c => new NamedCheck(c.Name, () => c.Check(request)))],
                external,
                actionHash,
                approval,
                rerunRequested));
            decision = AgentGovernance.EffectDecision(
                seed, slot.WorkflowId, context.JobId, context.Attempt, govern.ActionId, govern.Effect, actionHash, controls.Epoch, verdict,
                store.Bounds.MaxGovernanceDetailBytes);
            decidedAt = clock.GetUtcNow();
            var reserved = verdict.Decision == GovernanceDecision.Allow && spend is not null
                ? await budgets.ReserveAsync(
                    new BudgetReservation
                    {
                        ReservationId = decision.RecordId,
                        WorkflowId = slot.WorkflowId,
                        JobId = context.JobId,
                        Attempt = context.Attempt,
                        Bound = bound,
                        Lines = lines,
                        Decision = decision,
                    },
                    decidedAt, cancellationToken: cancellationToken).ConfigureAwait(false)
                : null;
            if (reserved is BudgetReserveResult.Denied denied)
            {
                verdict = BudgetRules.Refused(verdict, govern.Effect, denied);
                decision = AgentGovernance.EffectDecision(
                    seed, slot.WorkflowId, context.JobId, context.Attempt, govern.ActionId, govern.Effect, actionHash, controls.Epoch, verdict,
                    store.Bounds.MaxGovernanceDetailBytes);
                reserved = null;
            }
            var written = reserved switch
            {
                BudgetReserveResult.Reserved => GovernanceWriteResult.Recorded,
                BudgetReserveResult.AlreadyReserved => GovernanceWriteResult.AlreadyRecorded,
                BudgetReserveResult.AttemptNotLive => GovernanceWriteResult.AttemptNotLive,
                BudgetReserveResult.EpochMoved => GovernanceWriteResult.EpochMoved,
                BudgetReserveResult.ApprovalUsed => GovernanceWriteResult.ApprovalUsed,
                _ => await audit.RecordDecisionAsync(decision, decidedAt, cancellationToken: cancellationToken).ConfigureAwait(false),
            };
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
                        Reason = verdict.ReasonCode == BudgetRules.ExhaustedCode ? HoldReason.BudgetExhausted : HoldReason.Paused,
                        ControlId = verdict.HoldControl!.Value,
                    },
                    clock.GetUtcNow(), cancellationToken: cancellationToken).ConfigureAwait(false);
                if (!await HeldAsync(store, seed, slot.Slot, slot.ParentOutput, context, held, clock, slot.Nodes, BudgetFits(budgets, lines, bound), cancellationToken)
                        .ConfigureAwait(false))
                {
                    throw new InvalidOperationException($"Agent run {seed.RunId}: holding governed slot {context.JobId} returned {held.GetType().Name}.");
                }
                return;
            case GovernanceDecision.Allow:
                object handler;
                try
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    handler = registration!.CreateHandler(slot.Services);
                }
                catch when (spend is not null)
                {
                    if (await budgets.ReleaseAsync(decision.RecordId, cancellationToken: CancellationToken.None).ConfigureAwait(false) == BudgetCloseResult.Closed
                        && bound > 0)
                    {
                        await ResumeHeldOnHardAsync(store, seed.RunId, lines, clock, CancellationToken.None).ConfigureAwait(false);
                    }
                    throw;
                }
                var (result, actual, unreadable) = await registration.DispatchAsync(
                    handler, parsed!.Effect, new EffectContext(seed.RunId, context.JobId, govern.ActionId, context.Attempt), slot.Agent,
                    cancellationToken).ConfigureAwait(false);
                List<GovernanceRecord> outcome = [AgentGovernance.Outcome(decision)];
                if (spend is not null)
                {
                    await budgets.SettleAsync(decision.RecordId, actual, cancellationToken: CancellationToken.None).ConfigureAwait(false);
                    if (unreadable is not null)
                    {
                        AgentLog.ActualUnreadable(logger, seed.RunId, govern.Effect, unreadable);
                        outcome.Add(AgentGovernance.ActualUnreadable(decision, spend.Unit, bound, unreadable));
                    }
                    else if (actual > bound)
                    {
                        outcome.Add(AgentGovernance.BoundExceeded(decision, spend.Unit, bound, actual.Value));
                    }
                }
                await audit.AppendGovernanceRecordsAsync(outcome, clock.GetUtcNow(), cancellationToken: CancellationToken.None).ConfigureAwait(false);
                if ((actual ?? bound) < bound)
                {
                    await ResumeHeldAsync(store, seed.RunId, lines, clock, CancellationToken.None).ConfigureAwait(false);
                }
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
        context.SetOutput<SlotOutput>(
            output with { Nodes = slot.Nodes, SegmentStart = SlotOutput.SegmentStartAfter(slot.ParentOutput), RoutedBy = slot.Agent.Definition.Version },
            AgentJson.Default.SlotOutput);
        var appendedAt = clock.GetUtcNow();
        await AppendAsync(
            store, seed, slot.WorkflowId, context, [AgentRuns.Successor(context.JobId, slot.RawSeed, catalog.Queue, slot.Tags, appendedAt)], appendedAt,
            cancellationToken).ConfigureAwait(false);
        if (govern.Approval is { } asked && Approvals.EndsTheWait(verdict.Decision))
        {
            await ExpireUnusedAnswersAsync(store, seed.RunId, context, asked.ActionHash, clock).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Expires the answers to the approval of <paramref name="actionHash"/> that no slot took, once this attempt
    /// decided the action and appended its successor. Only the answers read while this attempt is still live
    /// after the read expire: an attempt that is not live never is again, so no retry had opened a later round at
    /// the read, and an answer to a later round comes after it, with a higher sequence. A failure is logged, and
    /// the answers then expire at their retention.
    /// </summary>
    private async ValueTask ExpireUnusedAnswersAsync(IJobStore store, Guid runId, JobContext context, string actionHash, TimeProvider clock)
    {
        var inbox = (ISignalInboxStore)store;
        var key = Approvals.WaitKey(actionHash);
        try
        {
            if ((await inbox.ListRunSignalsAsync(runId, key, CancellationToken.None).ConfigureAwait(false)).LastOrDefault() is { } last
                && EffectRules.IsLive(await store.GetJobAsync(context.JobId, CancellationToken.None).ConfigureAwait(false), context.Attempt, clock.GetUtcNow()))
            {
                await inbox.ExpireSignalsAsync(runId, key, last.Sequence, clock.GetUtcNow(), cancellationToken: CancellationToken.None).ConfigureAwait(false);
            }
        }
        catch (Exception exception)
        {
            AgentLog.UnusedAnswersNotExpired(logger, exception, runId);
        }
    }

    /// <summary>
    /// The answer to the approval <paramref name="wait"/> names: the one a slot of the action took before and
    /// that is not in <paramref name="turnedAway"/>, else the one this slot takes from the inbox, or Expired at
    /// the deadline. Null when the slot is done instead: it holds, for a control or until the answer or the
    /// deadline, or the run ended. A drain that names this slot makes its wait's successor due at once, so the
    /// run ends Drained there.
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
        if (await HeldAsync(store, slot.Seed, slot.Slot, slot.ParentOutput, context, decided, clock, slot.Nodes, null, cancellationToken).ConfigureAwait(false))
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
                        govern.Effect, govern.ActionId, govern.Parameters, wait.Required, wait.ActionHash, wait.Deadline, govern.Then)
                    {
                        Nodes = slot.Nodes,
                        SegmentStart = SlotOutput.SegmentStartAfter(slot.ParentOutput),
                        RoutedBy = slot.Agent.Definition.Version,
                    },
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

    /// <summary>
    /// For a governed slot whose effect spends, whether the budget its hold names takes its reservation now; null
    /// for any other slot.
    /// </summary>
    private Func<Guid, CancellationToken, ValueTask<bool>>? BudgetFitsOf(IJobStore store, RegisteredAgent agent, AgentSeed seed, Guid workflowId, SlotWork work)
        => work is SlotWork.Govern govern
           && catalog.Governance.Find(govern.Effect) is { Spend: { } spend } registration
           && registration.Parse(govern.Parameters, agent) is EffectParse.Parsed parsed
            ? BudgetFits(
                (IBudgetStore)store, BudgetRules.Lines(seed, workflowId, spend.Unit, agent.RunBudgets, catalog.Governance.Budgets, Ancestors(seed)),
                spend.BoundOf(parsed.Effect).Bound)
            : null;

    /// <summary>The runs above <paramref name="seed"/>'s run, whose budgets its spend draws on too.</summary>
    private static IReadOnlyList<Guid> Ancestors(AgentSeed seed) => [.. seed.Chain.Select(above => above.RunId)];

    /// <summary>
    /// True when the budget of <paramref name="lines"/> that a hold names takes one more reservation of
    /// <paramref name="bound"/> now. Only that budget is read: a settle or a change of it is the one that finds
    /// the hold, so a run that another budget still blocks resumes, and holds again on that budget.
    /// </summary>
    private static Func<Guid, CancellationToken, ValueTask<bool>> BudgetFits(IBudgetStore budgets, IReadOnlyList<NewBudget> lines, long? bound)
        => async (hold, cancellationToken) =>
        {
            NewBudget[] held = [.. lines.Where(l => BudgetRules.HoldId(l.BudgetKey) == hold)];
            return BudgetRules.Fits(held, await budgets.GetBudgetsAsync([.. held.Select(l => l.BudgetKey)], cancellationToken).ConfigureAwait(false), bound);
        };

    /// <summary>
    /// Enqueues the resume pass of each budget of <paramref name="lines"/> that holds a run. The pass's id comes
    /// from the budget and the first hold it will resume, so a settle while that pass waits to start finds it and
    /// enqueues none: the pass has paged nothing yet. A pass that started may have paged past a hold, so a settle
    /// then enqueues one of its own. A failure is logged and not thrown, so the caller's own result stands; the
    /// held runs then wait for the next settle or change of their budget.
    /// </summary>
    private async ValueTask ResumeHeldAsync(IJobStore store, Guid runId, IReadOnlyList<NewBudget> lines, TimeProvider clock, CancellationToken cancellationToken)
    {
        try
        {
            foreach (var line in lines)
            {
                var hold = BudgetRules.HoldId(line.BudgetKey);
                var now = clock.GetUtcNow();
                if (await ((ISignalInboxStore)store).FindControlHoldsAsync(hold, now, null, 1, cancellationToken).ConfigureAwait(false) is not [var first])
                {
                    continue;
                }
                var pass = AgentControlSweep.BudgetResume(hold, LineageIds.Derive(hold, first.DecidingSlotId.ToString("D")), catalog.Queue, now);
                if (await store.EnqueueAsync(pass, now, cancellationToken: cancellationToken).ConfigureAwait(false) == EnqueueResult.Duplicate
                    && await store.GetJobAsync(pass.JobId, cancellationToken).ConfigureAwait(false) is not { State: JobState.Scheduled, Attempt: 0 })
                {
                    await store.EnqueueAsync(pass with { JobId = Guid.NewGuid() }, now, cancellationToken: cancellationToken).ConfigureAwait(false);
                }
            }
        }
        catch (Exception exception)
        {
            AgentLog.BudgetResumeFailed(logger, exception, runId);
        }
    }

    /// <summary>
    /// <see cref="ResumeHeldAsync"/> for the budgets of <paramref name="lines"/> whose stored mode is Hard. A failed
    /// read is logged and resumes none.
    /// </summary>
    private async ValueTask ResumeHeldOnHardAsync(IJobStore store, Guid runId, IReadOnlyList<NewBudget> lines, TimeProvider clock, CancellationToken cancellationToken)
    {
        IReadOnlyList<BudgetRow> rows;
        try
        {
            rows = await ((IBudgetStore)store).GetBudgetsAsync([.. lines.Select(l => l.BudgetKey)], cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            AgentLog.BudgetResumeFailed(logger, exception, runId);
            return;
        }
        var hard = rows.Where(r => r.Mode == BudgetMode.Hard).Select(r => r.BudgetKey).ToHashSet(StringComparer.Ordinal);
        await ResumeHeldAsync(store, runId, [.. lines.Where(l => hard.Contains(l.BudgetKey))], clock, cancellationToken).ConfigureAwait(false);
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
