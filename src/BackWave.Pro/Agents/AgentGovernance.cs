using System.Buffers;
using System.Text;
using System.Text.Json;
using BackWave.Storage;

namespace BackWave.Pro.Agents;

/// <summary>A read of the governance audit trail through <see cref="AgentOperator.ListGovernanceRecordsAsync"/>.</summary>
public sealed record AgentGovernanceQuery
{
    /// <summary>The last sequence of the previous page, or 0 for the first page.</summary>
    public long After { get; init; }

    /// <summary>The largest page, at least 1. Defaults to 100.</summary>
    public int Limit { get; init; } = 100;

    /// <summary>Only the records of this run, or null.</summary>
    public Guid? RunId { get; init; }

    /// <summary>
    /// Only the records of this node execution or governed step, or null: for example the decisions, approvals, and
    /// outcomes of the effect that a slot from <see cref="AgentMonitor.ListSlotsAsync"/> governed.
    /// </summary>
    public Guid? ExecutionId { get; init; }

    /// <summary>Only the records of this kind, or null.</summary>
    public GovernanceRecordKind? Kind { get; init; }

    /// <summary>Only the records of runs that started with every one of these scope attributes.</summary>
    public ScopeAttributes Attributes { get; init; } = ScopeAttributes.Empty;
}

/// <summary>
/// What <see cref="AgentControlGates.AuthorizeViewGovernance"/> lets one read see: every record, or only the
/// records of runs with some scope attributes, and the protected detail or not.
/// </summary>
public sealed record GovernanceAccess
{
    private GovernanceAccess(ScopeAttributes filter) => Filter = filter;

    /// <summary>Every record, the records that name no run included, without the detail.</summary>
    public static GovernanceAccess Everything { get; } = new(ScopeAttributes.Empty);

    /// <summary>Only the records of runs that started with every one of <paramref name="attributes"/>, without the detail.</summary>
    /// <param name="attributes">At least one scope attribute, for example <c>tenant=acme</c>.</param>
    /// <returns>The access.</returns>
    /// <exception cref="ArgumentException"><paramref name="attributes"/> is empty. Use <see cref="Everything"/> to see every record.</exception>
    public static GovernanceAccess Only(ScopeAttributes attributes)
    {
        ArgumentNullException.ThrowIfNull(attributes);
        return attributes.Count > 0
            ? new(attributes)
            : throw new ArgumentException("A filtered access names at least one scope attribute. Use GovernanceAccess.Everything to see every record.", nameof(attributes));
    }

    /// <summary>The scope attributes every record's run must have; empty for every record.</summary>
    public ScopeAttributes Filter { get; }

    /// <summary>
    /// Whether the read sees each record's protected <see cref="GovernanceRecord.Detail"/>: parameters, policy
    /// traces, and free-text reasons. False by default, which returns the detail as null.
    /// </summary>
    public bool ViewSensitiveData { get; init; }
}

/// <summary>The detail of a bound-exceeded <see cref="GovernanceRecordKind.BudgetEvent"/> record.</summary>
internal sealed record BoundExceededDetail(string Unit, long? Bound, long Actual, string Reason);

/// <summary>The detail of an actual-unreadable <see cref="GovernanceRecordKind.BudgetEvent"/> record.</summary>
internal sealed record ActualUnreadableDetail(string Unit, long? Bound, string Reason);

/// <summary>The detail of a budget-set <see cref="GovernanceRecordKind.BudgetEvent"/> record.</summary>
internal sealed record BudgetSetDetail(string Budget, string Mode, long Limit, string Reason);

/// <summary>What the earlier decisions on an action leave the attempt about to decide it.</summary>
/// <param name="Unknown">The OutcomeUnknown records that close every earlier Allow with no outcome.</param>
/// <param name="MayHaveHappened">Whether an earlier attempt was allowed to dispatch the effect.</param>
internal sealed record EarlierDispatches(IReadOnlyList<GovernanceRecord> Unknown, bool MayHaveHappened);

/// <summary>The governance records BackWave Agents writes, as pure functions of committed data.</summary>
internal static class AgentGovernance
{
    /// <summary>The records <see cref="AgentCleanup"/> deletes in one store call.</summary>
    public const int PurgeBatch = 500;

    /// <summary>The open dispatches the governance sweep reads in one store call.</summary>
    private const int SweepPage = 100;

    /// <summary>
    /// The <see cref="GovernanceRecordKind.RunStarted"/> record of <paramref name="seed"/>'s run, with the run's
    /// index rows as its audit attributes. Its id comes from the run alone, so every write of it is one record.
    /// </summary>
    public static GovernanceRecord RunStarted(AgentSeed seed) => new()
    {
        RecordId = GovernanceRecordIds.Derive(seed.RunId, GovernanceRecordKind.RunStarted, 0),
        Kind = GovernanceRecordKind.RunStarted,
        RunId = seed.RunId,
        SegmentId = seed.RunId,
        ActorKind = GovernanceActorKind.Application,
        Actor = seed.Principal,
        Subject = seed.Subject,
        Agent = seed.Agent,
        DefinitionVersion = seed.Version,
        Deployment = seed.Deployment,
        ControlEpoch = seed.StartEpoch,
        RunAttributes = AgentRuns.IndexRows(seed),
    };

    /// <summary>
    /// The <see cref="GovernanceRecordKind.EffectDecision"/> record of attempt <paramref name="attempt"/> of the
    /// governed slot <paramref name="execution"/>, decided under control epoch <paramref name="epoch"/>. Its
    /// detail holds the reason and the trace, cut to the detail bound of <paramref name="bounds"/>. A held decision names
    /// the control that holds the run as its related id, and a RequireApproval that turned an answer away
    /// names that answer.
    /// </summary>
    public static GovernanceRecord EffectDecision(
        AgentSeed seed, Guid segment, Guid execution, int attempt, Guid action, string effect, string? actionHash, long epoch,
        PolicyVerdict verdict, ApprovalEvidence approval, StoreBounds bounds) => new()
    {
        RecordId = GovernanceRecordIds.Derive(execution, GovernanceRecordKind.EffectDecision, attempt),
        Kind = GovernanceRecordKind.EffectDecision,
        RunId = seed.RunId,
        SegmentId = segment,
        ExecutionId = execution,
        Attempt = attempt,
        ActionId = action,
        RelatedId = verdict.HoldControl ?? verdict.TurnedAway,
        ActorKind = GovernanceActorKind.Agent,
        Actor = seed.Principal,
        Subject = seed.Subject,
        Agent = seed.Agent,
        DefinitionVersion = seed.Version,
        Deployment = seed.Deployment,
        Capability = verdict.Capability,
        Effect = effect,
        Decision = verdict.Decision,
        ReasonCode = verdict.ReasonCode,
        ActionHash = actionHash,
        Approver = Cut(Approvals.ApproverOf(approval, verdict), bounds.MaxGovernanceTextLength),
        ApprovalId = verdict.ApprovalId,
        ControlEpoch = epoch,
        Detail = Detail(verdict, bounds.MaxGovernanceDetailBytes),
    };

    /// <summary>
    /// The <see cref="GovernanceRecordKind.SignalDecision"/> record of the sender check of <paramref name="signal"/>,
    /// which attempt <paramref name="attempt"/> of the waiting slot <paramref name="execution"/> claimed under control
    /// epoch <paramref name="epoch"/>. Its id comes from the signal alone, so the signal is judged once whichever
    /// attempt records it. Its related id is the signal, and its actor the sender as posted, cut to the store's bound.
    /// </summary>
    public static GovernanceRecord SignalDecision(
        AgentSeed seed, Guid segment, Guid execution, int attempt, InboxSignal signal, long epoch, PolicyVerdict verdict, StoreBounds bounds) => new()
    {
        RecordId = GovernanceRecordIds.Derive(signal.SignalId, GovernanceRecordKind.SignalDecision, 0),
        Kind = GovernanceRecordKind.SignalDecision,
        RunId = seed.RunId,
        SegmentId = segment,
        ExecutionId = execution,
        Attempt = attempt,
        RelatedId = signal.SignalId,
        ActorKind = GovernanceActorKind.Application,
        Actor = Cut(signal.Sender, bounds.MaxGovernanceTextLength),
        Subject = seed.Subject,
        Agent = seed.Agent,
        DefinitionVersion = seed.Version,
        Deployment = seed.Deployment,
        Resource = signal.WaitKey,
        Decision = verdict.Decision,
        ReasonCode = verdict.ReasonCode,
        ControlEpoch = epoch,
        Detail = Detail(verdict, bounds.MaxGovernanceDetailBytes),
    };

    /// <summary>The outcome of a <see cref="GovernanceRecordKind.RerunRequested"/> record written before its rerun slot is appended.</summary>
    public const string RerunPending = "Pending";

    /// <summary>
    /// The <see cref="GovernanceRecordKind.RerunRequested"/> record of <paramref name="actor"/>'s request for rerun
    /// slot <paramref name="rerun"/>, which runs <paramref name="of"/> again, for <paramref name="reason"/>. Each actor's
    /// request has its own record. Its related id is <paramref name="of"/>, the target of the Core cancel record,
    /// and its outcome <see cref="RerunPending"/>, or what the request did when that is known at once.
    /// </summary>
    public static GovernanceRecord RerunRequested(AgentSeed seed, Guid segment, Guid rerun, Guid of, string actor, string reason, string outcome)
        => Rerun(seed, segment, rerun, of, GovernanceRecordKind.RerunRequested) with
        {
            RecordId = RerunRequestId(rerun, actor, 0),
            ActorKind = GovernanceActorKind.Operator,
            Actor = actor,
            Outcome = outcome,
            Detail = Encoding.UTF8.GetBytes(reason),
        };

    /// <summary>
    /// The record that completes the pending <paramref name="request"/> with <paramref name="outcome"/>: what the
    /// cancel did, or why the append was refused. The trail is insert-only, so it is a second
    /// <see cref="GovernanceRecordKind.RerunRequested"/> record, whose related id is the request's record.
    /// </summary>
    public static GovernanceRecord RerunRequestOutcome(GovernanceRecord request, string outcome) => request with
    {
        RecordId = RerunRequestId(request.ExecutionId!.Value, request.Actor!, 1),
        RelatedId = request.RecordId,
        Outcome = outcome,
        Detail = null,
    };

    private static Guid RerunRequestId(Guid rerun, string actor, int step)
        => GovernanceRecordIds.Derive(LineageIds.Derive(rerun, "request:" + actor), GovernanceRecordKind.RerunRequested, step);

    /// <summary>
    /// The <see cref="GovernanceRecordKind.RerunResolved"/> record of rerun slot <paramref name="rerun"/>: how
    /// <paramref name="of"/> ended, and whether the rerun runs its node again.
    /// </summary>
    public static GovernanceRecord RerunResolved(AgentSeed seed, Guid segment, Guid rerun, Guid of, RerunResolution resolution, bool ran)
        => Rerun(seed, segment, rerun, of, GovernanceRecordKind.RerunResolved) with
        {
            ActorKind = GovernanceActorKind.System,
            Outcome = resolution.ToString(),
            ReasonCode = ran ? "ran" : "no-op",
        };

    private static GovernanceRecord Rerun(AgentSeed seed, Guid segment, Guid rerun, Guid of, GovernanceRecordKind kind) => new()
    {
        RecordId = GovernanceRecordIds.Derive(rerun, kind, 0),
        Kind = kind,
        RunId = seed.RunId,
        SegmentId = segment,
        ExecutionId = rerun,
        RelatedId = of,
        Subject = seed.Subject,
        Agent = seed.Agent,
        DefinitionVersion = seed.Version,
        Deployment = seed.Deployment,
    };

    /// <summary>The <see cref="GovernanceRecordKind.Outcome"/> record of the allowed <paramref name="decision"/>, whose dispatch returned.</summary>
    public static GovernanceRecord Outcome(GovernanceRecord decision) => OutcomeOf(decision, GovernanceRecordKind.Outcome, GovernanceActorKind.Agent, "Succeeded");

    /// <summary>
    /// The <see cref="GovernanceRecordKind.OutcomeUnknown"/> record of the allowed <paramref name="decision"/>,
    /// whose attempt ended before it recorded the outcome. Its id comes from the decision's execution and
    /// attempt, so the next attempt and the sweep write one record.
    /// </summary>
    public static GovernanceRecord OutcomeUnknown(GovernanceRecord decision)
        => OutcomeOf(decision, GovernanceRecordKind.OutcomeUnknown, GovernanceActorKind.System, "Unknown");

    /// <summary>
    /// The <see cref="GovernanceRecordKind.BudgetEvent"/> record of the allowed <paramref name="decision"/>, whose
    /// dispatch spent <paramref name="actual"/>, more than its <paramref name="bound"/> of <paramref name="unit"/>.
    /// Its id comes from the decision's execution and attempt, so a retry writes one record.
    /// </summary>
    public static GovernanceRecord BoundExceeded(GovernanceRecord decision, string unit, long? bound, long actual) => BudgetEventOf(
        decision, "bound-exceeded", JsonSerializer.SerializeToUtf8Bytes(
            new BoundExceededDetail(unit, bound, actual, $"The dispatch spent {actual} {unit}, more than its bound of {bound}."),
            AgentJson.Default.BoundExceededDetail));

    /// <summary>
    /// The <see cref="GovernanceRecordKind.BudgetEvent"/> record of the allowed <paramref name="decision"/>, whose
    /// dispatch succeeded but whose actual could not be read, so it was charged its <paramref name="bound"/>.
    /// It takes the id <see cref="BoundExceeded"/> would, as one dispatch writes only one of them.
    /// </summary>
    public static GovernanceRecord ActualUnreadable(GovernanceRecord decision, string unit, long? bound, string reason) => BudgetEventOf(
        decision, BudgetRules.ActualUnreadableCode, JsonSerializer.SerializeToUtf8Bytes(
            new ActualUnreadableDetail(unit, bound, $"{reason} The dispatch was charged its bound of {bound}."), AgentJson.Default.ActualUnreadableDetail));

    private static GovernanceRecord BudgetEventOf(GovernanceRecord decision, string reasonCode, byte[] detail) => decision with
    {
        RecordId = GovernanceRecordIds.Derive(decision.ExecutionId!.Value, GovernanceRecordKind.BudgetEvent, decision.Attempt!.Value),
        Kind = GovernanceRecordKind.BudgetEvent,
        RelatedId = decision.RecordId,
        Decision = null,
        ReasonCode = reasonCode,
        Approver = null,
        ControlEpoch = null,
        Detail = detail,
        RunAttributes = [],
    };

    /// <summary>The <see cref="GovernanceRecordKind.BudgetEvent"/> record of an operator's change of budget <paramref name="key"/>.</summary>
    public static GovernanceRecord BudgetSet(AgentBudgetRequest request, string key, Guid? run) => new()
    {
        RecordId = GovernanceRecordIds.Derive(request.ChangeId, GovernanceRecordKind.BudgetEvent, 0),
        Kind = GovernanceRecordKind.BudgetEvent,
        RunId = run,
        RelatedId = request.ChangeId,
        ActorKind = GovernanceActorKind.Operator,
        Actor = request.Actor,
        ReasonCode = "budget-set",
        Detail = JsonSerializer.SerializeToUtf8Bytes(
            new BudgetSetDetail(key, request.Mode.ToString(), request.Limit, request.Reason ?? $"{request.Actor} set budget {key} to {request.Mode} {request.Limit}."),
            AgentJson.Default.BudgetSetDetail),
    };

    private static GovernanceRecord OutcomeOf(GovernanceRecord decision, GovernanceRecordKind kind, GovernanceActorKind actor, string outcome) => decision with
    {
        RecordId = GovernanceRecordIds.Derive(decision.ExecutionId!.Value, kind, decision.Attempt!.Value),
        Kind = kind,
        RelatedId = decision.RecordId,
        ActorKind = actor,
        Decision = null,
        ReasonCode = null,
        Approver = null,
        ControlEpoch = null,
        Outcome = outcome,
        Detail = null,
        RunAttributes = [],
    };

    /// <summary>
    /// What <paramref name="action"/>, every record of one action, leaves attempt <paramref name="attempt"/> of
    /// <paramref name="execution"/>: an Allow of any other attempt, in this execution or another, means the
    /// effect may have happened, and one that no Outcome or OutcomeUnknown names gets an OutcomeUnknown.
    /// </summary>
    public static EarlierDispatches EarlierDispatches(IReadOnlyList<GovernanceRecord> action, Guid execution, int attempt)
    {
        var allows = action
            .Where(r => r is { Kind: GovernanceRecordKind.EffectDecision, Decision: GovernanceDecision.Allow } && (r.ExecutionId, r.Attempt) != (execution, attempt))
            .ToList();
        var closed = action
            .Where(r => r.Kind is GovernanceRecordKind.Outcome or GovernanceRecordKind.OutcomeUnknown)
            .Select(r => r.RelatedId)
            .ToHashSet();
        return new([.. allows.Where(allow => !closed.Contains(allow.RecordId)).Select(OutcomeUnknown)], allows.Count > 0);
    }

    /// <summary>The verdict a recorded decision holds, as <see cref="EffectDecision"/> wrote it.</summary>
    public static PolicyVerdict VerdictOf(GovernanceRecord decision)
    {
        var reason = decision.ReasonCode ?? "";
        if (decision.Detail is { Length: > 0 } detail)
        {
            using var document = JsonDocument.Parse(detail);
            reason = document.RootElement.TryGetProperty("reason", out var text) ? text.GetString() ?? reason : reason;
        }
        return new PolicyVerdict(
            decision.Decision!.Value, decision.ReasonCode ?? "", reason, decision.Capability,
            decision.Decision == GovernanceDecision.Held ? decision.RelatedId : null, [], decision.ApprovalId,
            decision.Decision == GovernanceDecision.RequireApproval ? decision.RelatedId : null);
    }

    /// <summary>
    /// The reason and the trace as JSON, at most <paramref name="maxBytes"/>: the last trace lines go first, and
    /// then the reason is cut to half its characters at a time, never inside a surrogate pair. Null when even an
    /// empty reason does not fit.
    /// </summary>
    private static byte[]? Detail(PolicyVerdict verdict, int maxBytes)
    {
        var trace = verdict.Trace.Count;
        var reason = verdict.Reason;
        while (true)
        {
            var buffer = new ArrayBufferWriter<byte>();
            using (var writer = new Utf8JsonWriter(buffer))
            {
                writer.WriteStartObject();
                writer.WriteString("reason", reason);
                writer.WriteStartArray("trace");
                foreach (var line in verdict.Trace.Take(trace))
                {
                    writer.WriteStringValue(line);
                }
                writer.WriteEndArray();
                writer.WriteEndObject();
            }
            if (buffer.WrittenCount <= maxBytes)
            {
                return buffer.WrittenSpan.ToArray();
            }
            if (trace > 0)
            {
                trace--;
            }
            else if (reason.Length > 0)
            {
                reason = HalfOf(reason);
            }
            else
            {
                return null;
            }
        }
    }

    private static string HalfOf(string text)
    {
        var keep = text.EnumerateRunes().Count() / 2;
        return text[..text.EnumerateRunes().Take(keep).Sum(rune => rune.Utf16SequenceLength)];
    }

    /// <summary>
    /// Records <see cref="GovernanceRecordKind.OutcomeUnknown"/> for every open dispatch whose execution no
    /// attempt runs again: its job is gone or ended. A dispatch whose execution still runs gets its record from
    /// that execution's next attempt.
    /// </summary>
    /// <returns>How many it recorded.</returns>
    public static async ValueTask<int> SweepOpenDispatchesAsync(IJobStore store, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var audit = (IGovernanceAuditStore)store;
        var recorded = 0;
        var after = 0L;
        while (await audit.ListOpenDispatchesAsync(null, after, SweepPage, cancellationToken).ConfigureAwait(false) is { Count: > 0 } page)
        {
            var abandoned = new List<GovernanceRecord>();
            foreach (var open in page)
            {
                if (EffectRules.IsAbandoned(await store.GetJobAsync(open.Record.ExecutionId!.Value, cancellationToken).ConfigureAwait(false)))
                {
                    abandoned.Add(OutcomeUnknown(open.Record));
                }
            }
            if (abandoned.Count > 0)
            {
                var results = await audit.AppendGovernanceRecordsAsync(abandoned, now, cancellationToken: cancellationToken).ConfigureAwait(false);
                recorded += results.Count(r => r == GovernanceWriteResult.Recorded);
            }
            after = page[^1].Sequence;
        }
        return recorded;
    }

    /// <summary>Charges every reservation whose attempt is dead at <paramref name="now"/> at its bound, a batch at a time.</summary>
    public static async ValueTask<int> ReclaimBudgetsAsync(IBudgetStore budgets, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var total = 0;
        int reclaimed;
        do
        {
            reclaimed = await budgets.ReclaimAsync(now, PurgeBatch, cancellationToken).ConfigureAwait(false);
            total += reclaimed;
        }
        while (reclaimed == PurgeBatch);
        return total;
    }

    /// <summary>Deletes every record past <paramref name="retention"/> at <paramref name="now"/> that no hold keeps, a batch at a time.</summary>
    public static async ValueTask<int> PurgeAsync(IGovernanceAuditStore audit, DateTimeOffset now, TimeSpan retention, CancellationToken cancellationToken)
    {
        var cutoff = now - retention;
        var total = 0;
        int purged;
        do
        {
            purged = await audit.PurgeGovernanceRecordsAsync(cutoff, PurgeBatch, cancellationToken).ConfigureAwait(false);
            total += purged;
        }
        while (purged > 0);
        return total;
    }

    private static string? Cut(string? text, int max) => text is not null && text.Length > max ? text[..max] : text;
}
